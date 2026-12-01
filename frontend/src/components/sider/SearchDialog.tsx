import { useEffect, useState } from 'react'
import { useTranslate } from '../../i18n/index.js'
import { loadSession } from '../../services/chat/db.js'
import { selectSession, useChatStore } from '../../services/chat/store.js'
import { Modal } from '../base/Modal.js'
import styles from './SearchDialog.module.css'

type Hit = {
  key: string
  sessionId: string
  sessionTitle: string
  snippet: string
}

const messageText = (message: any): string =>
  message.role === 'user'
    ? message.content ?? ''
    : (message.blocks ?? [])
        .filter((block: any) => block.type === 'text')
        .map((block: any) => block.text ?? '')
        .join('\n')

/** 会话搜索：先匹配标题，再逐条加载会话匹配正文。 */
export const SearchDialog = ({ onClose }: { onClose: () => void }) => {
  const t = useTranslate()
  const sessions = useChatStore((state) => state.sessions)
  const [query, setQuery] = useState('')
  const [hits, setHits] = useState<Hit[]>([])
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    const value = query.trim().toLowerCase()
    if (!value) {
      setHits([])
      setBusy(false)
      return
    }

    let cancelled = false
    setBusy(true)
    const timer = window.setTimeout(async () => {
      const results: Hit[] = []
      for (const summary of sessions) {
        if (results.length >= 30) {
          break
        }

        if (summary.title.toLowerCase().includes(value)) {
          results.push({
            key: `title:${summary.id}`,
            sessionId: summary.id,
            sessionTitle: summary.title,
            snippet: summary.title,
          })
        }

        try {
          const session = await loadSession(summary.id)
          if (!session) {
            continue
          }

          for (const message of session.messages) {
            const text = messageText(message)
            const index = text.toLowerCase().indexOf(value)
            if (index >= 0) {
              results.push({
                key: `message:${summary.id}:${message.id}`,
                sessionId: summary.id,
                sessionTitle: summary.title,
                snippet: text.slice(Math.max(0, index - 24), index + value.length + 46),
              })
              break
            }
          }
        } catch {
          // 单条会话读取失败不影响其他结果
        }
      }

      if (!cancelled) {
        setHits(results.slice(0, 30))
        setBusy(false)
      }
    }, 200)

    return () => {
      cancelled = true
      window.clearTimeout(timer)
    }
  }, [query, sessions])

  return (
    <Modal
      title={t('searchSessions')}
      closable
      onClose={onClose}
      className={styles.dialog}
      mainClassName={styles.main}
    >
      <input
        className={styles.input}
        autoFocus
        value={query}
        placeholder={t('searchSessions')}
        onChange={(event) => setQuery(event.target.value)}
      />

      <div className={styles.results}>
        {busy && hits.length === 0 ? <div className={styles.empty}>…</div> : null}
        {!busy && query.trim() && hits.length === 0 ? (
          <div className={styles.empty}>{t('searchNoResults')}</div>
        ) : null}
        {hits.map((hit) => (
          <button
            key={hit.key}
            type="button"
            className={styles.hit}
            onClick={() => {
              selectSession(hit.sessionId)
              onClose()
            }}
          >
            <span className={styles.hitTitle}>{hit.sessionTitle}</span>
            <span className={styles.hitSnippet}>{hit.snippet}</span>
          </button>
        ))}
      </div>
    </Modal>
  )
}
