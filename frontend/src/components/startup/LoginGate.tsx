import { useState } from 'react'
import { BrandLogo } from '../base/BrandLogo.js'
import { useApiKeyForm } from '../settings/useApiKeyForm.js'
import styles from './LoginGate.module.css'

/** 启动登录界面：先输入 API Key，验证通过后进入应用 */
export const LoginGate = ({ onLoggedIn }: { onLoggedIn: () => void }) => {
  const [visible, setVisible] = useState(false)
  const form = useApiKeyForm(onLoggedIn)

  return (
    <div className={styles.gate}>
      <div className={styles.card}>
        <div className={styles.brand}>
          <BrandLogo size={40} />
          <span className={styles.name}>DeepSeek CE</span>
        </div>
        <h1 className={styles.title}>登录</h1>
        <p className={styles.subtitle}>输入 DeepSeek API Key 后开始使用</p>

        <div className={styles.inputWrap}>
          <input
            className={styles.input}
            type={visible ? 'text' : 'password'}
            placeholder="sk-..."
            autoComplete="off"
            spellCheck={false}
            autoFocus
            value={form.value}
            onChange={(event) => form.setValue(event.target.value)}
            onKeyDown={(event) => {
              if (event.key === 'Enter' && !event.nativeEvent.isComposing) {
                void form.submit()
              }
            }}
          />
          <button
            type="button"
            className={styles.eye}
            onClick={() => setVisible((value) => !value)}
            tabIndex={-1}
          >
            {visible ? '隐藏' : '显示'}
          </button>
        </div>

        <button
          type="button"
          className={styles.submit}
          disabled={form.verifying || !form.value.trim()}
          onClick={() => void form.submit()}
        >
          {form.verifying ? '验证中…' : '登录'}
        </button>

        {form.error ? <div className={styles.error}>{form.error}</div> : null}
        <div className={styles.hint}>API Key 只保存在本机，不会上传到第三方。</div>
      </div>
    </div>
  )
}
