import { useEffect, useState } from 'react'
import { useTranslate } from '../../i18n/index.js'
import styles from './AccountPanel.module.css'

type AccountState = {
  loggedIn: boolean
  name?: string | null
  phone?: string | null
  email?: string | null
  avatar?: string | null
  balance?: string | null
}

const maskPhone = (phone?: string | null) => {
  if (!phone) {
    return ''
  }
  return phone.length >= 7 ? `${phone.slice(0, 3)}******${phone.slice(-2)}` : phone
}

type BridgeMessage = {
  type?: string
  id?: string | null
  payload?: unknown
}

type Pending = {
  resolve: (value: any) => void
  reject: (error: unknown) => void
}

const pending = new Map<string, Pending>()
let sequence = 0
let listening = false

const webview = () => (window as any).chrome?.webview

const listen = () => {
  if (listening || !webview()) {
    return
  }

  listening = true
  webview().addEventListener('message', (event: MessageEvent<BridgeMessage>) => {
    const data = event.data
    if (!data?.id) {
      return
    }

    const item = pending.get(data.id)
    if (!item) {
      return
    }

    pending.delete(data.id)
    item.resolve(data.payload)
  })
}

const bridgePost = (type: string, payload?: unknown) => {
  listen()
  try {
    webview()?.postMessage({ type, payload })
  } catch {
    // 非 WebView2 环境忽略
  }
}

const bridgeRequest = <T,>(type: string, payload?: unknown, timeout = 15000): Promise<T> =>
  new Promise<T>((resolve, reject) => {
    listen()
    const bridge = webview()
    if (!bridge) {
      reject(new Error('bridge unavailable'))
      return
    }

    const id = `account-${++sequence}`
    const timer = window.setTimeout(() => {
      pending.delete(id)
      reject(new Error('timeout'))
    }, timeout)

    pending.set(id, {
      resolve: (value) => {
        window.clearTimeout(timer)
        resolve(value as T)
      },
      reject: (error) => {
        window.clearTimeout(timer)
        reject(error)
      },
    })

    bridge.postMessage({ type, id, payload })
  })

const openPlatform = (url: string) => bridgePost('account.open', { url })

/** 账户管理：平台账号卡片 + 当前 API Key 余额。 */
export const AccountPanel = () => {
  const t = useTranslate()
  const [account, setAccount] = useState<AccountState>({ loggedIn: false })
  const [balance, setBalance] = useState<string | null>(null)

  useEffect(() => {
    let cancelled = false

    const load = async () => {
      try {
        const state = await bridgeRequest<AccountState>('account.state')
        if (!cancelled && state) {
          setAccount(state)
          if (state.balance) {
            setBalance(state.balance)
          }
        }
      } catch {
        // 忽略
      }
    }

    void load()

    const handler = (event: MessageEvent<BridgeMessage>) => {
      if (event.data?.type === 'account.profile' && event.data.payload) {
        const payload = event.data.payload as AccountState
        setAccount({ ...payload, loggedIn: true })
        if (payload.balance) {
          setBalance(payload.balance)
        }
      }
    }

    webview()?.addEventListener('message', handler)
    return () => {
      cancelled = true
      webview()?.removeEventListener('message', handler)
    }
  }, [])

  useEffect(() => {
    if (!account.loggedIn) {
      return
    }

    let cancelled = false
    const refresh = async () => {
      try {
        const result = await bridgeRequest<{ ok: boolean; balance?: string }>(
          'account.refresh',
          undefined,
          12000
        )
        if (!cancelled && result?.ok && result.balance) {
          setBalance(result.balance)
        }
      } catch {
        // 刷新失败保留上次余额
      }
    }

    const timer = window.setInterval(refresh, 15000)
    return () => {
      cancelled = true
      window.clearInterval(timer)
    }
  }, [account.loggedIn])

  const login = () => {
    if (account.loggedIn) {
      openPlatform('https://platform.deepseek.com/profile')
      return
    }
    bridgePost('account.login')
  }

  const logout = async () => {
    try {
      await bridgeRequest('account.logout')
    } catch {
      // 即使桥接失败也回到未登录展示
    }
    setAccount({ loggedIn: false })
    setBalance(null)
  }

  const amountText = account.loggedIn && balance ? `¥${balance}` : '--'

  return (
    <div className={styles.panel}>
      <div className={styles.accountCard}>
        {account.avatar ? (
          <img className={styles.avatar} src={account.avatar} alt="" />
        ) : (
          <span className={styles.avatarEmpty} aria-hidden="true" />
        )}

        <div className={styles.accountText}>
          <div className={styles.accountName}>
            {account.loggedIn ? account.name || account.email || '已登录' : t('accountLogin')}
          </div>
          {account.loggedIn && account.phone ? (
            <div className={styles.accountPhone}>{maskPhone(account.phone)}</div>
          ) : null}
        </div>

        <button type="button" className={styles.accountAction} onClick={login}>
          {account.loggedIn ? `${t('accountMoreInfo')} ↗` : t('accountLogin')}
        </button>
      </div>

      <div className={styles.balanceCard}>
        <div className={styles.balanceRow}>
          <span className={styles.balanceLabel}>{t('accountBalance')}</span>
          <span className={styles.balanceValue}>{amountText}</span>
        </div>

        <div className={styles.balanceDivider} />

        <div className={styles.balanceBottom}>
          <button
            type="button"
            className={styles.moreButton}
            onClick={() => openPlatform('https://platform.deepseek.com/usage')}
          >
            {t('accountMore')}
          </button>

          <div className={styles.balanceButtons}>
            {account.loggedIn ? (
              <button type="button" className={styles.logoutButton} onClick={() => void logout()}>
                {t('accountLogout')}
              </button>
            ) : null}
            <button
              type="button"
              className={styles.outlineButton}
              onClick={() => openPlatform('https://platform.deepseek.com/usage')}
            >
              {t('accountUsage')}
            </button>
            <button
              type="button"
              className={styles.primaryButton}
              onClick={() => openPlatform('https://platform.deepseek.com/top_up')}
            >
              {t('accountTopUp')}
            </button>
          </div>
        </div>
      </div>
    </div>
  )
}
