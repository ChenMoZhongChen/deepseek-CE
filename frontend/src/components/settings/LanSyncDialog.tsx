import clsx from 'clsx'
import jsQRModule from 'jsqr'
import qrcode from 'qrcode-generator'
import { useCallback, useEffect, useRef, useState } from 'react'
import { useTranslate } from '../../i18n/index.js'
import {
  cancelSync,
  createSyncReceiver,
  isSyncBridgeAvailable,
  joinSync,
  startHostSync,
  SyncNativeError,
  type SyncReceiver,
} from '../../services/sync/lanBridge.js'
import {
  createSyncBundle,
  mergeSyncBundle,
  SyncError,
  type SyncMergeResult,
} from '../../services/sync/syncBundle.js'
import { Button } from '../base/Button.js'
import { Modal } from '../base/Modal.js'
import styles from './LanSyncDialog.module.css'

type View = 'choose' | 'host' | 'scan' | 'result'
type Phase = 'idle' | 'preparing' | 'waiting' | 'transferring' | 'merging'
type Progress = { received: number; total: number } | null

type JsQrFunction = (
  data: Uint8ClampedArray,
  width: number,
  height: number,
  options?: { inversionAttempts?: 'dontInvert' | 'onlyInvert' | 'attemptBoth' | 'invertFirst' }
) => { data: string } | null

// jsqr 主入口是 CJS 且类型声明为 ESM default；兼容两种打包结果。
const jsQRCandidate: unknown = jsQRModule
const runJsQR: JsQrFunction =
  typeof jsQRCandidate === 'function'
    ? (jsQRCandidate as JsQrFunction)
    : typeof (jsQRCandidate as { default?: unknown }).default === 'function'
      ? (jsQRCandidate as { default: JsQrFunction }).default
      : () => null

const makeQr = (value: string): string => {
  const qr = qrcode(0, 'M')
  qr.addData(value)
  qr.make()
  return qr.createDataURL(8, 2)
}

const errorCodeOf = (error: unknown): string => {
  if (error instanceof SyncNativeError || error instanceof SyncError) {
    return error.code
  }
  return error instanceof Error ? error.message : String(error)
}

const toPercent = (progress: Progress): number => {
  if (!progress || progress.total <= 0) {return 0}
  return Math.min(100, Math.round((progress.received / progress.total) * 100))
}

/** 从相册图片中识别二维码：按多种缩放尝试，兼容截图、拍照与相册原图。 */
const decodeQrFromImageFile = async (
  file: File,
  sharedCanvas: HTMLCanvasElement | null
): Promise<string | null> => {
  const objectUrl = URL.createObjectURL(file)
  const image = new Image()
  image.src = objectUrl
  try {
    await image.decode()
    const naturalWidth = image.naturalWidth || image.width
    const naturalHeight = image.naturalHeight || image.height
    if (!naturalWidth || !naturalHeight) {return null}
    const maxSide = Math.max(naturalWidth, naturalHeight)
    const sizes = [
      ...new Set([3000, 2000, 1400, 1000, 700, 480].map((size) => Math.min(size, maxSide))),
    ].filter((size) => size >= 160)
    const canvas = sharedCanvas ?? document.createElement('canvas')
    for (const side of sizes) {
      const scale = side / maxSide
      const width = Math.max(1, Math.round(naturalWidth * scale))
      const height = Math.max(1, Math.round(naturalHeight * scale))
      if (canvas.width !== width) {canvas.width = width}
      if (canvas.height !== height) {canvas.height = height}
      const context = canvas.getContext('2d', { willReadFrequently: true })
      if (!context) {continue}
      context.drawImage(image, 0, 0, width, height)
      const pixels = context.getImageData(0, 0, width, height)
      try {
        const code = runJsQR(pixels.data, width, height, { inversionAttempts: 'attemptBoth' })
        if (code?.data) {return code.data}
      } catch {
        // 单次缩放识别失败继续尝试其他尺寸
      }
    }
    return null
  } finally {
    URL.revokeObjectURL(objectUrl)
  }
}

const shortAddress = (value: string) => value.replace(/^http:\/\//, '').replace(/\/sync\/.*$/, '')

/** 扫码同步：显示二维码（被扫码）或扫码、从相册选图、输入地址连接另一台设备。 */
export const LanSyncDialog = ({ onClose }: { onClose: () => void }) => {
  const t = useTranslate()
  const bridgeAvailable = isSyncBridgeAvailable()
  const [view, setView] = useState<View>('choose')
  const [phase, setPhase] = useState<Phase>('idle')
  const [errorCode, setErrorCode] = useState<string | null>(null)
  const [hostUrl, setHostUrl] = useState('')
  const [hostUrls, setHostUrls] = useState<string[]>([])
  const [qrUrl, setQrUrl] = useState('')
  const [manualUrl, setManualUrl] = useState('')
  const [result, setResult] = useState<SyncMergeResult | null>(null)
  const [progress, setProgress] = useState<Progress>(null)
  const [cameraOn, setCameraOn] = useState(false)
  const [cameraError, setCameraError] = useState<string | null>(null)
  const [albumBusy, setAlbumBusy] = useState(false)
  const [albumError, setAlbumError] = useState<string | null>(null)
  const aliveRef = useRef(true)
  const busyRef = useRef(false)
  const receiverRef = useRef<SyncReceiver | null>(null)
  const streamRef = useRef<MediaStream | null>(null)
  const timerRef = useRef<number | null>(null)
  const videoRef = useRef<HTMLVideoElement>(null)
  const imageInputRef = useRef<HTMLInputElement>(null)
  const canvasRef = useRef<HTMLCanvasElement | null>(null)
  const connectRef = useRef<(url: string) => void>(() => {})

  const stopCamera = useCallback(() => {
    if (timerRef.current !== null) {
      window.clearInterval(timerRef.current)
      timerRef.current = null
    }
    const stream = streamRef.current
    streamRef.current = null
    if (stream) {
      stream.getTracks().forEach((track) => track.stop())
    }
    const video = videoRef.current
    if (video) {
      video.srcObject = null
    }
    setCameraOn(false)
  }, [])

  useEffect(() => {
    aliveRef.current = true
    return () => {
      aliveRef.current = false
      stopCamera()
      receiverRef.current?.cancel()
      receiverRef.current?.dispose()
      receiverRef.current = null
      void cancelSync()
    }
  }, [stopCamera])

  const fail = (error: unknown) => {
    if (!aliveRef.current) {return}
    stopCamera()
    receiverRef.current?.dispose()
    receiverRef.current = null
    setPhase('idle')
    setErrorCode(errorCodeOf(error))
    void cancelSync()
  }

  const describeError = (code: string): string => {
    switch (code) {
      case 'noNetwork':
        return t('lanSyncNoNetwork')
      case 'invalidUrl':
        return t('lanSyncInvalidUrl')
      case 'tooLarge':
      case 'syncTooLarge':
        return t('lanSyncTooLarge')
      case 'syncInvalidBundle':
        return t('lanSyncInvalidBundle')
      case 'timeout':
        return t('lanSyncTimeout')
      case 'http':
      case 'unreachable':
        return t('lanSyncUnreachable')
      case 'io':
        return t('lanSyncIo')
      case 'busy':
        return t('lanSyncBusy')
      case 'bridge-unavailable':
        return t('lanSyncBridgeUnavailable')
      case 'canceled':
        return t('lanSyncCancel')
      default:
        return t('lanSyncFailed', { message: code })
    }
  }

  const mergeReceived = async (received: Blob) => {
    if (!aliveRef.current) {return}
    setPhase('merging')
    const merged = await mergeSyncBundle(received)
    if (!aliveRef.current) {return}
    setProgress(null)
    setResult(merged)
    setPhase('idle')
    setView('result')
    setHostUrl('')
    setHostUrls([])
    setQrUrl('')
  }

  const startHost = async () => {
    if (busyRef.current || !bridgeAvailable) {return}
    busyRef.current = true
    stopCamera()
    setErrorCode(null)
    setResult(null)
    setProgress(null)
    setHostUrl('')
    setHostUrls([])
    setQrUrl('')
    setAlbumError(null)
    setView('host')
    setPhase('preparing')
    const receiver = createSyncReceiver((received, total) => {
      if (!aliveRef.current) {return}
      setProgress({ received, total })
      setPhase((current) => (current === 'waiting' ? 'transferring' : current))
    })
    receiverRef.current = receiver
    try {
      const bundle = await createSyncBundle()
      if (!aliveRef.current) {return}
      const { url, urls } = await startHostSync(bundle.blob)
      if (!aliveRef.current) {return}
      setHostUrls(urls)
      setHostUrl(url)
      setQrUrl(makeQr(url))
      setPhase('waiting')
      const received = await receiver.wait()
      if (!aliveRef.current) {return}
      await mergeReceived(received)
    } catch (error) {
      fail(error)
    } finally {
      busyRef.current = false
      if (receiverRef.current === receiver) {
        receiverRef.current = null
      }
      receiver.dispose()
      void cancelSync()
    }
  }

  const startJoin = async (rawUrl: string) => {
    const url = rawUrl.trim()
    if (busyRef.current || !bridgeAvailable) {return}
    const parsed = (() => {
      try {
        return new URL(url)
      } catch {
        return null
      }
    })()
    if (!parsed || parsed.protocol !== 'http:' || !parsed.hostname) {
      setErrorCode('invalidUrl')
      return
    }
    busyRef.current = true
    stopCamera()
    setView('scan')
    setPhase('preparing')
    setErrorCode(null)
    setResult(null)
    setProgress(null)
    setCameraError(null)
    setAlbumError(null)
    const receiver = createSyncReceiver((received, total) => {
      if (!aliveRef.current) {return}
      setProgress({ received, total })
      setPhase((current) => (current === 'preparing' ? 'transferring' : current))
    })
    receiverRef.current = receiver
    try {
      const bundle = await createSyncBundle()
      if (!aliveRef.current) {return}
      setPhase('transferring')
      await joinSync(url, bundle.blob)
      if (!aliveRef.current) {return}
      const received = await receiver.wait()
      if (!aliveRef.current) {return}
      await mergeReceived(received)
    } catch (error) {
      fail(error)
    } finally {
      busyRef.current = false
      if (receiverRef.current === receiver) {
        receiverRef.current = null
      }
      receiver.dispose()
      void cancelSync()
    }
  }

  const handleQRImage = async (file: File) => {
    if (busyRef.current || !aliveRef.current) {return}
    stopCamera()
    setAlbumBusy(true)
    setAlbumError(null)
    setErrorCode(null)
    try {
      const decoded = await decodeQrFromImageFile(file, canvasRef.current)
      if (!aliveRef.current) {return}
      if (!decoded) {
        setAlbumBusy(false)
        setAlbumError('no-qr')
        window.setTimeout(() => {
          if (aliveRef.current) {void startCamera()}
        }, 60)
        return
      }
      setAlbumBusy(false)
      await startJoin(decoded)
    } catch {
      if (!aliveRef.current) {return}
      setAlbumBusy(false)
      setAlbumError('read-failed')
      window.setTimeout(() => {
        if (aliveRef.current) {void startCamera()}
      }, 60)
    }
  }

  const scanTick = useCallback(() => {
    const video = videoRef.current
    if (!video || !streamRef.current || video.readyState < 2 || video.videoWidth === 0) {return}
    const canvas = canvasRef.current ?? (canvasRef.current = document.createElement('canvas'))
    const context = canvas.getContext('2d', { willReadFrequently: true })
    if (!context) {return}
    const scale = Math.min(1, 900 / Math.max(video.videoWidth, video.videoHeight))
    const width = Math.max(1, Math.round(video.videoWidth * scale))
    const height = Math.max(1, Math.round(video.videoHeight * scale))
    if (canvas.width !== width || canvas.height !== height) {
      canvas.width = width
      canvas.height = height
    }
    context.drawImage(video, 0, 0, width, height)
    const image = context.getImageData(0, 0, width, height)
    try {
      const code = runJsQR(image.data, width, height, { inversionAttempts: 'attemptBoth' })
      if (code?.data) {
        stopCamera()
        connectRef.current(code.data)
      }
    } catch {
      // 单帧解析失败继续下一帧
    }
  }, [stopCamera])

  const startCamera = useCallback(async () => {
    if (!aliveRef.current || busyRef.current) {return}
    setCameraError(null)
    if (!navigator.mediaDevices?.getUserMedia) {
      setCameraError('unsupported')
      return
    }
    stopCamera()
    try {
      const stream = await navigator.mediaDevices.getUserMedia({
        video: { facingMode: { ideal: 'environment' } },
        audio: false,
      })
      if (!aliveRef.current) {
        stream.getTracks().forEach((track) => track.stop())
        return
      }
      const video = videoRef.current
      if (!video) {
        stream.getTracks().forEach((track) => track.stop())
        setCameraError('no-video')
        return
      }
      streamRef.current = stream
      video.srcObject = stream
      video.muted = true
      try {
        await video.play()
      } catch {
        // WebView 可能要求用户手势后才真正播放，扫描循环会等待有效画面
      }
      if (!aliveRef.current) {
        stopCamera()
        return
      }
      setCameraOn(true)
      if (timerRef.current === null) {
        timerRef.current = window.setInterval(scanTick, 180)
      }
    } catch (error) {
      if (aliveRef.current) {
        setCameraError(error instanceof Error ? error.name : 'error')
      }
    }
  }, [scanTick, stopCamera])

  connectRef.current = (url: string) => {
    void startJoin(url)
  }

  const enterScan = () => {
    setView('scan')
    setPhase('idle')
    setErrorCode(null)
    setCameraError(null)
    setAlbumError(null)
    window.setTimeout(() => {
      if (aliveRef.current) {void startCamera()}
    }, 60)
  }

  const resetToChoose = () => {
    stopCamera()
    receiverRef.current?.cancel()
    receiverRef.current?.dispose()
    receiverRef.current = null
    setView('choose')
    setPhase('idle')
    setErrorCode(null)
    setHostUrl('')
    setHostUrls([])
    setQrUrl('')
    setProgress(null)
    setResult(null)
    setCameraError(null)
    setAlbumError(null)
    setAlbumBusy(false)
    void cancelSync()
  }

  const handleClose = () => {
    stopCamera()
    receiverRef.current?.cancel()
    receiverRef.current?.dispose()
    receiverRef.current = null
    setAlbumError(null)
    setAlbumBusy(false)
    void cancelSync()
    onClose()
  }

  const percent = toPercent(progress)
  const manualForm = (
    <form
      className={styles.manual}
      onSubmit={(event) => {
        event.preventDefault()
        void startJoin(manualUrl)
      }}
    >
      <label className={styles.manualLabel} htmlFor="dsce-sync-url">
        {t('lanSyncManualLabel')}
      </label>
      <div className={styles.manualRow}>
        <input
          id="dsce-sync-url"
          className={styles.input}
          value={manualUrl}
          onChange={(event) => setManualUrl(event.target.value)}
          placeholder={t('lanSyncManualPlaceholder')}
          autoComplete="off"
          autoCapitalize="off"
          spellCheck={false}
        />
        <Button variant="outlined" size="m" type="submit" disabled={!manualUrl.trim() || phase !== 'idle'}>
          {t('lanSyncConnect')}
        </Button>
      </div>
    </form>
  )

  return (
    <Modal title={t('lanSyncTitle')} closable className={styles.dialog} onClose={handleClose}>
      <div className={styles.body}>
        {!bridgeAvailable ? (
          <div className={styles.error}>{t('lanSyncBridgeUnavailable')}</div>
        ) : view === 'choose' ? (
          <>
            <p className={styles.intro}>{t('lanSyncIntro')}</p>
            <div className={styles.choices}>
              <button type="button" className={styles.choice} disabled={phase !== 'idle'} onClick={() => void startHost()}>
                <span className={styles.choiceTitle}>{t('lanSyncShowQr')}</span>
                <span className={styles.choiceHint}>{t('lanSyncShowQrHint')}</span>
              </button>
              <button type="button" className={styles.choice} disabled={phase !== 'idle'} onClick={enterScan}>
                <span className={styles.choiceTitle}>{t('lanSyncScan')}</span>
                <span className={styles.choiceHint}>{t('lanSyncScanHint')}</span>
              </button>
            </div>
            {manualForm}
            {errorCode ? <div className={styles.error}>{describeError(errorCode)}</div> : null}
          </>
        ) : view === 'host' ? (
          <>
            {phase === 'preparing' ? <div className={styles.status}>{t('lanSyncPreparing')}</div> : null}
            {qrUrl ? (
              <div className={styles.host}>
                <div className={styles.qrCard}>
                  <img className={styles.qr} src={qrUrl} alt={t('lanSyncTitle')} />
                </div>
                <div className={styles.status}>
                  {phase === 'merging'
                    ? t('lanSyncMerging')
                    : progress && progress.total > 0
                      ? t('lanSyncReceiving', { percent })
                        : t('lanSyncWaiting')}
                </div>
                {hostUrls.length > 1 ? (
                  <>
                    <div className={styles.urlLabel}>{t('lanSyncOtherAddresses')}</div>
                    <div className={styles.addressChips}>
                      {hostUrls.map((url) => (
                        <button
                          key={url}
                          type="button"
                          title={url}
                          className={clsx(styles.addressChip, url === hostUrl && styles.addressChipActive)}
                          onClick={() => {
                            setHostUrl(url)
                            setQrUrl(makeQr(url))
                          }}
                        >
                          {shortAddress(url)}
                        </button>
                      ))}
                    </div>
                  </>
                ) : null}
                <div className={styles.urlLabel}>{t('lanSyncHostAddressLabel')}</div>
                <code className={styles.url}>{hostUrl}</code>
                <div className={styles.tip}>{t('lanSyncHostTip')}</div>
              </div>
            ) : null}
            {errorCode ? <div className={styles.error}>{describeError(errorCode)}</div> : null}
            <div className={styles.actions}>
              {errorCode ? (
                <>
                  <Button variant="outlined" onClick={resetToChoose}>{t('lanSyncBack')}</Button>
                  <Button variant="outlined" onClick={() => void startHost()}>{t('lanSyncRetry')}</Button>
                </>
              ) : (
                <Button variant="outlined" onClick={handleClose}>{t('lanSyncCancel')}</Button>
              )}
            </div>
          </>
        ) : view === 'scan' ? (
          <>
            <input
              ref={imageInputRef}
              type="file"
              accept="image/*"
              hidden
              onChange={(event) => {
                const file = event.target.files?.[0]
                event.target.value = ''
                if (file) {void handleQRImage(file)}
              }}
            />
            {phase === 'idle' && !errorCode ? (
              <div className={styles.scanBox}>
                <video ref={videoRef} className={clsx(styles.video, cameraOn && styles.videoActive)} playsInline muted />
                {!cameraOn ? (
                  <div className={styles.cameraPlaceholder}>
                    {cameraError ? t('lanSyncCameraError') : t('lanSyncCameraStarting')}
                  </div>
                ) : null}
                {cameraOn ? <div className={styles.scanHint}>{t('lanSyncScanning')}</div> : null}
              </div>
            ) : null}
            {phase === 'preparing' ? <div className={styles.status}>{t('lanSyncPreparing')}</div> : null}
            {phase === 'transferring' ? (
              <div className={styles.status}>
                {progress && progress.total > 0 ? t('lanSyncReceiving', { percent }) : t('lanSyncTransferring')}
              </div>
            ) : null}
            {phase === 'merging' ? <div className={styles.status}>{t('lanSyncMerging')}</div> : null}
            {errorCode ? <div className={styles.error}>{describeError(errorCode)}</div> : null}
            {phase === 'idle' ? (
              <>
                <div className={styles.albumRow}>
                  <Button
                    variant="outlined"
                    disabled={albumBusy}
                    onClick={() => {
                      setAlbumError(null)
                      imageInputRef.current?.click()
                    }}
                  >
                    {albumBusy ? t('lanSyncPickImageBusy') : t('lanSyncPickImage')}
                  </Button>
                  {cameraError ? (
                    <Button variant="outlined" onClick={() => void startCamera()}>{t('lanSyncCameraRetry')}</Button>
                  ) : null}
                </div>
                {albumError ? <div className={styles.error}>{t('lanSyncPickImageFailed')}</div> : null}
                {manualForm}
              </>
            ) : null}
            <div className={styles.actions}>
              {phase === 'idle' ? (
                <Button variant="outlined" onClick={resetToChoose}>{t('lanSyncBack')}</Button>
              ) : (
                <Button variant="outlined" onClick={handleClose}>{t('lanSyncCancel')}</Button>
              )}
            </div>
          </>
        ) : (
          <>
            <div className={styles.resultTitle}>{t('lanSyncResultTitle')}</div>
            <div className={styles.status}>
              {result && result.added + result.updated + result.filesAdded > 0
                ? t('lanSyncResult', {
                    added: result.added,
                    updated: result.updated,
                    skipped: result.skipped,
                    files: result.filesAdded,
                  })
                : t('lanSyncUpToDate')}
            </div>
            <div className={styles.actions}>
              <Button onClick={handleClose}>{t('lanSyncDone')}</Button>
            </div>
          </>
        )}
      </div>
    </Modal>
  )
}
