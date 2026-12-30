import * as db from '../chat/db.js'
import { refreshSessionsFromStorage, useChatStore } from '../chat/store.js'
import type { Message, Session } from '../chat/types.js'
import { readArchive, isZipFile, readEntry, skipEntry } from '../chat/history/zipReader.js'
import type { ArchiveEntry } from '../chat/history/zipReader.js'
import { writeArchive } from '../chat/history/zipWriter.js'

const MANIFEST_PATH = 'manifest.json'
const FORMAT = 'dsce-sync'
const VERSION = 1
export const MAX_SYNC_BYTES = 512 * 1024 * 1024

export class SyncError extends Error {
  readonly code: 'syncInvalidBundle' | 'syncTooLarge'

  constructor(code: 'syncInvalidBundle' | 'syncTooLarge') {
    super(code)
    this.name = 'SyncError'
    this.code = code
  }
}

type SyncManifest = {
  format: typeof FORMAT
  version: typeof VERSION
  createdAt: number
  sessionCount: number
  files: { id: string; path: string }[]
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
  value !== null && typeof value === 'object' && !Array.isArray(value)

const isFiniteNumber = (value: unknown): value is number =>
  typeof value === 'number' && Number.isFinite(value)

const invalid = (): never => {
  throw new SyncError('syncInvalidBundle')
}

const jsonBlob = (value: unknown) => new Blob([JSON.stringify(value)], { type: 'application/json' })

const readJson = async (entry: ArchiveEntry) => {
  const text = await (await readEntry(entry)).text()
  try {
    return JSON.parse(text) as unknown
  } catch {
    return invalid()
  }
}

const parseManifest = (value: unknown): SyncManifest => {
  const item = isRecord(value) ? value : invalid()
  if (item.format !== FORMAT || item.version !== VERSION) {invalid()}
  const rawFiles = Array.isArray(item.files) ? item.files : invalid()
  if (rawFiles.length > 100_000) {invalid()}
  const files: { id: string; path: string }[] = []
  const ids = new Set<string>()
  const paths = new Set<string>()
  for (const raw of rawFiles) {
    const file = isRecord(raw) ? raw : invalid()
    const id = typeof file.id === 'string' && file.id ? file.id : invalid()
    const path = typeof file.path === 'string' && file.path.startsWith('files/') ? file.path : invalid()
    if (ids.has(id) || paths.has(path)) {invalid()}
    ids.add(id)
    paths.add(path)
    files.push({ id, path })
  }
  if (!Number.isInteger(item.sessionCount) || (item.sessionCount as number) < 0) {invalid()}
  return {
    format: FORMAT,
    version: VERSION,
    createdAt: isFiniteNumber(item.createdAt) ? item.createdAt : 0,
    sessionCount: item.sessionCount as number,
    files,
  }
}

const parseMessage = (value: unknown): Message => {
  const item = isRecord(value) ? value : invalid()
  const id = typeof item.id === 'string' && item.id ? item.id : invalid()
  const role = item.role === 'user' || item.role === 'assistant' ? item.role : invalid()
  if (!isFiniteNumber(item.createdAt)) {invalid()}
  if (role === 'user' && !Array.isArray(item.files)) {invalid()}
  if (role === 'assistant' && !Array.isArray(item.blocks)) {invalid()}
  return { ...item, id, role } as unknown as Message
}

const parseSession = (value: unknown): Session => {
  const item = isRecord(value) ? value : invalid()
  const id = typeof item.id === 'string' && item.id ? item.id : invalid()
  const createdAt = isFiniteNumber(item.createdAt) ? item.createdAt : invalid()
  const updatedAt = isFiniteNumber(item.updatedAt) ? item.updatedAt : invalid()
  const messages = Array.isArray(item.messages) ? item.messages.map(parseMessage) : invalid()
  const title =
    item.title === undefined ? '' : typeof item.title === 'string' ? item.title : invalid()
  const pinned =
    item.pinned === undefined
      ? false
      : typeof item.pinned === 'boolean'
        ? item.pinned
        : invalid()
  const pinnedAt =
    item.pinnedAt === undefined
      ? undefined
      : isFiniteNumber(item.pinnedAt)
        ? item.pinnedAt
        : invalid()
  return {
    ...(item as unknown as Session),
    id,
    title,
    createdAt,
    updatedAt,
    messages,
    pinned,
    ...(pinnedAt !== undefined ? { pinnedAt } : {}),
  }
}

export type SyncBundleInfo = { blob: Blob; sessionCount: number; fileCount: number }

/** 把本机会话与全部本地附件打成同步 ZIP；不包含 API Key、平台 Token 或其他设置。 */
export const createSyncBundle = async (): Promise<SyncBundleInfo> => {
  const { sessions: summaries, sessionCache } = useChatStore.getState()
  const sessionEntries: { name: string; blob: Blob }[] = []
  const fileIds = new Set<string>()
  for (const summary of summaries) {
    const cached = Object.hasOwn(sessionCache, summary.id) ? sessionCache[summary.id] : undefined
    const loaded = cached ?? (await db.loadSession(summary.id))
    if (!loaded) {
      continue
    }
    const snapshot: Session = { ...loaded, ...summary }
    sessionEntries.push({ name: `sessions/${sessionEntries.length}.json`, blob: jsonBlob(snapshot) })
    for (const message of snapshot.messages) {
      if (message.role !== 'user') {continue}
      for (const file of message.files) {fileIds.add(file.id)}
    }
  }
  const fileEntries: { name: string; blob: Blob }[] = []
  const manifestFiles: { id: string; path: string }[] = []
  for (const id of [...fileIds].sort()) {
    const blob = await db.loadFile(id)
    if (!blob) {continue}
    const path = `files/${manifestFiles.length}`
    manifestFiles.push({ id, path })
    fileEntries.push({ name: path, blob })
  }
  const manifest: SyncManifest = {
    format: FORMAT,
    version: VERSION,
    createdAt: Date.now(),
    sessionCount: sessionEntries.length,
    files: manifestFiles,
  }
  const blob = await writeArchive([
    { name: MANIFEST_PATH, blob: jsonBlob(manifest) },
    ...fileEntries,
    ...sessionEntries,
  ])
  if (blob.size > MAX_SYNC_BYTES) {
    throw new SyncError('syncTooLarge')
  }
  return { blob, sessionCount: sessionEntries.length, fileCount: manifestFiles.length }
}

export type SyncMergeResult = db.SyncMergeCounts & { filesAdded: number }

/** 合并另一台设备的同步包，按会话更新时间更新；不会删除本机会话。 */
export const mergeSyncBundle = async (input: Blob): Promise<SyncMergeResult> => {
  if (input.size > MAX_SYNC_BYTES) {
    throw new SyncError('syncTooLarge')
  }
  const file = input instanceof File ? input : new File([input], 'dsce-sync.zip', { type: 'application/zip' })
  try {
    if (!(await isZipFile(file))) {invalid()}
  } catch {
    invalid()
  }
  let manifest: SyncManifest | null = null
  let filesByPath = new Map<string, string>()
  const sessions: Session[] = []
  const sessionIds = new Set<string>()
  const seenFiles = new Set<string>()
  let filesAdded = 0
  try {
    for await (const entry of readArchive(file)) {
      if (manifest === null) {
        if (entry.path !== MANIFEST_PATH) {invalid()}
        manifest = parseManifest(await readJson(entry))
        filesByPath = new Map(manifest.files.map((item) => [item.path, item.id]))
        continue
      }
      const fileId = filesByPath.get(entry.path)
      if (fileId !== undefined) {
        const blob = await readEntry(entry)
        if (await db.importSyncFile(fileId, blob)) {filesAdded += 1}
        seenFiles.add(entry.path)
        continue
      }
      if (entry.path.startsWith('sessions/') && entry.path.endsWith('.json')) {
        const session = parseSession(await readJson(entry))
        if (sessionIds.has(session.id)) {invalid()}
        sessionIds.add(session.id)
        sessions.push(session)
        continue
      }
      await skipEntry(entry)
    }
  } catch (error) {
    if (error instanceof SyncError) {throw error}
    invalid()
  }
  if (
    manifest === null ||
    sessions.length !== manifest.sessionCount ||
    seenFiles.size !== manifest.files.length
  ) {
    invalid()
  }
  const counts = await db.mergeSyncSessions(sessions)
  await refreshSessionsFromStorage()
  return { ...counts, filesAdded }
}
