const CHUNK_BYTES = 128 * 1024
const REQUEST_TIMEOUT = 15_000
const JOIN_TIMEOUT = 15 * 60_000

type BridgeMessage = { type?: string; id?: string; payload?: unknown }
type BridgeLike = {
  postMessage(message: unknown): void
  addEventListener(type: 'message', handler: (event: MessageEvent<BridgeMessage>) => void): void
}

type NativeResult = { ok?: boolean; error?: string; url?: string; urls?: string[] }

export class SyncNativeError extends Error {
  readonly code: string

  constructor(code: string) {
    super(code)
    this.name = 'SyncNativeError'
    this.code = code
  }
}

const getBridge = (): BridgeLike | null => {
  const host = window as unknown as { chrome?: { webview?: BridgeLike } }
  return host.chrome?.webview ?? null
}

export const isSyncBridgeAvailable = () => getBridge() !== null

const eventListeners = new Set<(message: BridgeMessage) => void>()
const pending = new Map<
  string,
  { resolve: (value: unknown) => void; reject: (error: Error) => void; timer: number }
>()
let listening = false
let sequence = 0

const listen = () => {
  if (listening) {return}
  const bridge = getBridge()
  if (!bridge) {return}
  listening = true
  bridge.addEventListener('message', (event) => {
    const message = event.data
    if (!message || typeof message !== 'object') {return}
    if (typeof message.id === 'string') {
      const request = pending.get(message.id)
      if (request) {
        pending.delete(message.id)
        window.clearTimeout(request.timer)
        request.resolve(message.payload)
      }
      return
    }
    for (const listener of [...eventListeners]) {
      try {
        listener(message)
      } catch {
        // 单个监听器出错不影响其他监听器
      }
    }
  })
}

export const onSyncEvent = (listener: (message: BridgeMessage) => void) => {
  listen()
  eventListeners.add(listener)
  return () => {
    eventListeners.delete(listener)
  }
}

const post = (type: string, payload: unknown) => {
  listen()
  const bridge = getBridge()
  if (!bridge) {throw new SyncNativeError('bridge-unavailable')}
  bridge.postMessage({ type, payload })
}

const request = <T,>(type: string, payload: unknown, timeoutMs: number): Promise<T> =>
  new Promise<T>((resolve, reject) => {
    listen()
    const bridge = getBridge()
    if (!bridge) {
      reject(new SyncNativeError('bridge-unavailable'))
      return
    }
    const id = `sync-${++sequence}`
    const timer = window.setTimeout(() => {
      pending.delete(id)
      reject(new SyncNativeError('timeout'))
    }, timeoutMs)
    pending.set(id, {
      resolve: (value) => resolve(value as T),
      reject: (error) => reject(error),
      timer,
    })
    try {
      bridge.postMessage({ type, id, payload })
    } catch {
      window.clearTimeout(timer)
      pending.delete(id)
      reject(new SyncNativeError('bridge-unavailable'))
    }
  })

const asRecord = (value: unknown): Record<string, unknown> | null =>
  value !== null && typeof value === 'object' ? (value as Record<string, unknown>) : null

const asResult = (value: unknown): NativeResult => {
  const record = asRecord(value)
  if (!record) {throw new SyncNativeError('bad-response')}
  return {
    ok: record.ok === true,
    ...(typeof record.error === 'string' ? { error: record.error } : {}),
    ...(typeof record.url === 'string' ? { url: record.url } : {}),
    ...(Array.isArray(record.urls)
      ? { urls: record.urls.filter((item): item is string => typeof item === 'string') }
      : {}),
  }
}

const encodeBase64 = (bytes: Uint8Array): string => {
  let binary = ''
  const step = 0x8000
  for (let offset = 0; offset < bytes.length; offset += step) {
    binary += String.fromCharCode(...bytes.subarray(offset, Math.min(offset + step, bytes.length)))
  }
  return btoa(binary)
}

export const decodeBase64 = (base64: string): Uint8Array => {
  const binary = atob(base64)
  const bytes = new Uint8Array(binary.length)
  for (let index = 0; index < binary.length; index += 1) {
    bytes[index] = binary.charCodeAt(index)
  }
  return bytes
}

const sendChunks = async (kind: 'sync.host' | 'sync.join', blob: Blob) => {
  let offset = 0
  while (offset < blob.size) {
    const bytes = new Uint8Array(await blob.slice(offset, offset + CHUNK_BYTES).arrayBuffer())
    post(`${kind}.chunk`, { data: encodeBase64(bytes) })
    offset += bytes.length
    // 让出主线程，避免大历史打包/发送时界面卡住
    await new Promise((resolve) => window.setTimeout(resolve, 0))
  }
}

const beginUpload = async (kind: 'sync.host' | 'sync.join', blob: Blob) => {
  const begin = asResult(await request(`${kind}.begin`, {}, REQUEST_TIMEOUT))
  if (!begin.ok) {throw new SyncNativeError(begin.error ?? 'io')}
  await sendChunks(kind, blob)
}

export type HostSyncEndpoint = { url: string; urls: string[] }

/** 开始被扫码：上传同步包、启动本地同步服务，返回二维码地址与本机全部可用地址。 */
export const startHostSync = async (blob: Blob): Promise<HostSyncEndpoint> => {
  await beginUpload('sync.host', blob)
  const end = asResult(await request('sync.host.end', {}, 120_000))
  if (!end.ok || !end.url) {throw new SyncNativeError(end.error ?? 'io')}
  const urls = [...new Set(end.urls ?? [])].filter((url) => url.startsWith('http://'))
  return { url: end.url, urls: urls.length > 0 ? urls : [end.url] }
}

/** 扫码/手动地址连接另一台设备：上传自己的同步包并等待对方返回。 */
export const joinSync = async (url: string, blob: Blob): Promise<void> => {
  await beginUpload('sync.join', blob)
  const end = asResult(await request('sync.join.end', { url }, JOIN_TIMEOUT))
  if (!end.ok) {throw new SyncNativeError(end.error ?? 'http')}
}

export const cancelSync = async () => {
  try {
    await request('sync.cancel', {}, 5_000)
  } catch {
    // 关闭弹窗时尽力停止原生服务，不阻塞界面
  }
}

export type SyncReceiver = {
  wait: () => Promise<Blob>
  dispose: () => void
  cancel: () => void
}

/** 收集原生层推来的 sync.data.* 分块，拼成同步包；begin/chunk/end 可能早于 wait() 到达。 */
export const createSyncReceiver = (
  onProgress?: (received: number, total: number) => void
): SyncReceiver => {
  let parts: Uint8Array[] = []
  let total = 0
  let received = 0
  let settled = false
  let resolvePromise: ((blob: Blob) => void) | null = null
  let rejectPromise: ((error: Error) => void) | null = null
  const promise = new Promise<Blob>((resolve, reject) => {
    resolvePromise = resolve
    rejectPromise = reject
  })
  // 未处理拒绝会在弹窗卸载后变成未捕获异常；吞掉它，调用方仍可 await 到错误。
  promise.catch(() => {})
  const off = onSyncEvent((message) => {
    const payload = asRecord(message.payload)
    if (message.type === 'sync.data.begin') {
      parts = []
      received = 0
      total = typeof payload?.size === 'number' ? payload.size : 0
      onProgress?.(0, total)
      return
    }
    if (message.type === 'sync.data.chunk') {
      const data = payload?.data
      if (typeof data !== 'string' || settled) {return}
      try {
        const bytes = decodeBase64(data)
        parts.push(bytes)
        received += bytes.length
        onProgress?.(received, total)
      } catch {
        // 坏块由末尾尺寸校验/合并校验兜底
      }
      return
    }
    if (message.type === 'sync.data.end') {
      if (settled) {return}
      settled = true
      const blob = new Blob(parts as BlobPart[], { type: 'application/zip' })
      if (total > 0 && blob.size !== total) {
        rejectPromise?.(new SyncNativeError('io'))
        return
      }
      resolvePromise?.(blob)
      return
    }
    if (message.type === 'sync.data.error') {
      if (settled) {return}
      settled = true
      const code = typeof payload?.error === 'string' ? payload.error : 'io'
      rejectPromise?.(new SyncNativeError(code))
    }
  })
  const cancel = () => {
    if (settled) {return}
    settled = true
    rejectPromise?.(new SyncNativeError('canceled'))
    off()
  }
  return { wait: () => promise, dispose: off, cancel }
}
