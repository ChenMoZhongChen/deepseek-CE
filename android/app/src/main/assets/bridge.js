(function () {
  if (window.__dsAndroidBridge) return;
  window.__dsAndroidBridge = true;

  const listeners = [];
  const native = window.DsNative;
  let nativeKey = '';
  try { nativeKey = native.getApiKey() || ''; } catch (error) {}

  const post = (type, payload) => {
    try { native.postMessage(JSON.stringify({ type: type, payload: payload })); } catch (error) {}
  };

  window.addEventListener('error', (event) => {
    post('app.log', { message: 'js-error: ' + event.message + ' @ ' + event.filename + ':' + event.lineno });
  });
  window.addEventListener('unhandledrejection', (event) => {
    const reason = event.reason;
    post('app.log', { message: 'js-rejection: ' + (reason && (reason.stack || reason.message) ? (reason.stack || reason.message) : String(reason)) });
  });

  window.chrome = window.chrome || {};
  window.chrome.webview = {
    postMessage: (message) => {
      try { native.postMessage(JSON.stringify(message)); } catch (error) {}
    },
    addEventListener: (type, handler) => {
      if (type === 'message' && typeof handler === 'function') listeners.push(handler);
    },
    removeEventListener: (type, handler) => {
      const index = listeners.indexOf(handler);
      if (index >= 0) listeners.splice(index, 1);
    },
  };

  window.__dsPostToPage = (raw) => {
    let data;
    try { data = typeof raw === 'string' ? JSON.parse(raw) : raw; } catch (error) { return; }
    for (const handler of listeners.slice()) {
      try { handler({ data: data }); } catch (error) {}
    }
  };

  try {
    const proto = Storage.prototype;
    const getItem = proto.getItem;
    const setItem = proto.setItem;
    const removeItem = proto.removeItem;
    proto.getItem = function (key) {
      if (key === 'chat-demo:api-key') return nativeKey || null;
      return getItem.call(this, key);
    };
    proto.setItem = function (key, value) {
      if (key === 'chat-demo:api-key') {
        nativeKey = value;
        try { native.setApiKey(value); } catch (error) {}
        return;
      }
      return setItem.call(this, key, value);
    };
    proto.removeItem = function (key) {
      if (key === 'chat-demo:api-key') {
        nativeKey = '';
        try { native.clearApiKey(); } catch (error) {}
        return;
      }
      return removeItem.call(this, key);
    };
  } catch (error) {}

  const mountPlatform = () => {
    if (location.hostname !== 'platform.deepseek.com') return;
    if (document.getElementById('ds-platform-back')) return;

    const style = document.createElement('style');
    style.textContent = `
      aside, [class*="sider"], [class*="Sidebar"], [class*="sidebar"], .semi-navigation { display: none !important; }
      [class*="layout"] { padding-left: 0 !important; }
      #ds-platform-header { position: fixed; top: 0; left: 0; right: 0; height: 40px; z-index: 2147483647; display: flex; align-items: center; padding: 0 12px; background: var(--dsw-alias-bg-base, #151517); border-bottom: 1px solid rgba(127,127,127,.22); }
      #ds-platform-back { display: flex; align-items: center; height: 28px; padding: 0 8px; margin-left: -8px; border: none; border-radius: 6px; background: transparent; color: var(--dsw-alias-label-secondary, #a3a3a3); font: 13px/1 system-ui, sans-serif; cursor: pointer; }
      ._47c279e { display: none !important; }
      #root { transform: translateY(40px); height: calc(100vh - 40px) !important; }
      html, body { scrollbar-width: none; }
    `;
    document.head.appendChild(style);

    const header = document.createElement('div');
    header.id = 'ds-platform-header';
    const back = document.createElement('button');
    back.id = 'ds-platform-back';
    back.textContent = '\u2190 \u8fd4\u56de DeepSeek CE';
    back.addEventListener('click', () => post('platform.back'));
    header.appendChild(back);
    document.body.appendChild(header);

    const hideTopUp = () => {
      if (location.pathname.indexOf('/usage') !== 0) return;
      document.querySelectorAll('button, a').forEach((element) => {
        if ((element.textContent || '').trim() === '\u53bb\u5145\u503c') element.style.display = 'none';
      });
    };

    const hideProfileExtras = () => {
      if (location.pathname.indexOf('/profile') !== 0) return;
      const textOf = (element) => (element.textContent || '').replace(/\s+/g, '').trim();
      document.querySelectorAll('button, a, [role="button"]').forEach((element) => {
        const text = textOf(element);
        if (text === '\u9000\u51fa\u767b\u5f55' || text === '\u6ce8\u9500') element.style.display = 'none';
      });
      document.querySelectorAll('div, span, label').forEach((element) => {
        if (element.children.length) return;
        const text = textOf(element);
        if (text !== '\u8272\u5f69\u4e3b\u9898' && text !== '\u8bed\u8a00') return;
        let row = element;
        for (let i = 0; i < 4 && row; i += 1) {
          const rect = row.getBoundingClientRect();
          if (rect.height > 20 && rect.height < 160 && row.querySelector('button, select, [role="combobox"], [class*="select"]')) {
            row.style.display = 'none';
            break;
          }
          row = row.parentElement;
        }
      });
    };

    const getToken = () => {
      try {
        const raw = localStorage.getItem('userToken');
        if (!raw) return null;
        const value = JSON.parse(raw);
        return typeof value === 'string' ? value : (value && value.value) || null;
      } catch (error) { return null; }
    };

    const authFetch = (url) => {
      const token = getToken();
      return fetch(url, { credentials: 'include', headers: token ? { Authorization: 'Bearer ' + token } : {} });
    };

    let sent = false;
    const tick = async () => {
      if (sent || /sign_in|signin|login/i.test(location.pathname)) return;
      let user = null;
      try {
        const response = await authFetch('/auth-api/v0/users/current');
        const json = await response.json();
        user = (json && json.data && json.data.biz_data) || null;
      } catch (error) {}
      let balance = '';
      try {
        const response = await authFetch('/api/v0/users/get_user_summary');
        const json = await response.json();
        const data = json && json.data && json.data.biz_data;
        if (data) {
          const wallets = [].concat(data.normal_wallets || [], data.bonus_wallets || []).filter((wallet) => wallet && wallet.currency === 'CNY');
          if (wallets.length) balance = wallets.reduce((sum, wallet) => sum + Number(wallet.balance || 0), 0).toFixed(2);
        }
      } catch (error) {}
      if (!user && !balance) return;
      sent = true;
      const profile = (user && user.id_profile) || {};
      let avatar = profile.picture || (user && user.avatar_url) || '';
      if (avatar && avatar.indexOf('http') !== 0) avatar = location.origin + (avatar.charAt(0) === '/' ? '' : '/') + avatar;
      post('account.profile', {
        name: profile.name || (user && user.name) || '',
        phone: (user && (user.mobile || user.mobile_number)) || '',
        email: (user && user.email) || '',
        avatar: avatar,
        balance: balance,
        token: getToken() || '',
      });
    };

    hideTopUp();
    hideProfileExtras();
    setInterval(() => { hideTopUp(); hideProfileExtras(); }, 1000);
    setInterval(tick, 1500);
    tick();
  };

  const mount = () => {
    try { mountPlatform(); } catch (error) {}
  };
  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', mount, { once: true });
  } else {
    mount();
  }
  window.__dsRemountPlatform = mountPlatform;
})();
