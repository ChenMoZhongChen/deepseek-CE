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

  const saveBlobFile = async (blob, name) => {
    try {
      const buffer = await blob.arrayBuffer();
      const bytes = new Uint8Array(buffer);
      const chunkSize = 128 * 1024;
      window.DsNative.beginFile(name || 'download', blob.type || 'application/octet-stream');
      for (let offset = 0; offset < bytes.length; offset += chunkSize) {
        const slice = bytes.subarray(offset, Math.min(offset + chunkSize, bytes.length));
        let binary = '';
        for (let i = 0; i < slice.length; i += 1) binary += String.fromCharCode(slice[i]);
        window.DsNative.appendFileChunk(btoa(binary));
      }
      window.DsNative.finishFile();
    } catch (error) {
      try { window.DsNative.cancelFile(); } catch (ignored) {}
      post('app.log', { message: 'save blob failed: ' + error });
    }
  };

  document.addEventListener('click', (event) => {
    const target = event.target;
    if (!target || !target.closest) return;
    const anchor = target.closest('a[download]');
    if (!anchor) return;
    const href = anchor.getAttribute('href') || '';
    if (!href.startsWith('blob:')) return;
    event.preventDefault();
    event.stopPropagation();
    const name = anchor.getAttribute('download') || 'download';
    fetch(href).then((response) => response.blob()).then((blob) => saveBlobFile(blob, name)).catch(() => {});
  }, true);

  // 导出历史等场景会用未挂载到 DOM 的 <a download> 触发下载，document 捕获不到，这里补上。
  try {
    if (window.HTMLAnchorElement && !window.__dsDownloadClickPatched) {
      window.__dsDownloadClickPatched = true;
      const nativeClick = HTMLAnchorElement.prototype.click;
      HTMLAnchorElement.prototype.click = function () {
        try {
          if (this.hasAttribute('download')) {
            const href = this.getAttribute('href') || '';
            if (href.startsWith('blob:')) {
              const name = this.getAttribute('download') || 'download';
              fetch(href).then((response) => response.blob()).then((blob) => saveBlobFile(blob, name)).catch(() => {});
              return;
            }
          }
        } catch (error) {}
        return nativeClick.apply(this, arguments);
      };
    }
  } catch (error) {}

  let edgeTouch = null;
  document.addEventListener('touchstart', (event) => {
    if (event.touches.length === 1) {
      edgeTouch = { x: event.touches[0].clientX, y: event.touches[0].clientY };
    }
  }, { passive: true });
  document.addEventListener('touchend', (event) => {
    if (!edgeTouch || event.changedTouches.length === 0) { edgeTouch = null; return; }
    const touch = event.changedTouches[0];
    const dx = touch.clientX - edgeTouch.x;
    const dy = touch.clientY - edgeTouch.y;
    const startX = edgeTouch.x;
    edgeTouch = null;
    if (Math.abs(dx) < 70 || Math.abs(dy) > 45) return;
    if (dx > 0 && startX < 32) {
      if (!document.querySelector('[class*="drawerMask"]')) {
        const openButton = document.querySelector('button[aria-label="打开边栏"], button[aria-label="Open sidebar"]');
        if (openButton) openButton.click();
      }
    } else if (dx < 0) {
      const mask = document.querySelector('[class*="drawerMask"]');
      if (mask) mask.click();
    }
  }, { passive: true });

  window.__dsAndroidBack = () => {
    try {
      if (document.querySelector('[role="dialog"][aria-modal="true"]') || document.querySelector('[role="menu"]')) {
        document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
        return true;
      }
      const mask = document.querySelector('[class*="drawerMask"]');
      if (mask) { mask.click(); return true; }
    } catch (error) {}
    return false;
  };

  // 外部分享：MainActivity 将文本和文件交给这里，文件走与「选择文件」相同的草稿/上传链路。
  const shareQueue = [];
  let shareBusy = false;
  const shareWait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

  const shareComposer = () => {
    const textarea = document.querySelector('textarea');
    if (!textarea || textarea.disabled) return null;
    const wrapper = textarea.parentElement && textarea.parentElement.parentElement;
    let input = wrapper ? wrapper.querySelector('input[type="file"]') : null;
    if (!input) input = document.querySelector('input[type="file"][multiple]');
    return { textarea: textarea, input: input };
  };

  const countDraftFiles = () => {
    const textarea = document.querySelector('textarea');
    if (!textarea) return 0;
    const root = textarea.parentElement && textarea.parentElement.parentElement;
    if (!root) return 0;
    return root.querySelectorAll('[class*="attachments-"] > *').length;
  };

  const shareHasKey = () => {
    try { return !!native.getApiKey(); } catch (error) { return false; }
  };

  const shareReady = (needsKey) => !!shareComposer() && (!needsKey || shareHasKey());

  const setComposerText = (textarea, value) => {
    try {
      const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set;
      setter.call(textarea, value);
      textarea.dispatchEvent(new Event('input', { bubbles: true }));
      return true;
    } catch (error) {
      post('app.log', { message: 'share set text failed: ' + error });
      return false;
    }
  };

  const shareTransfer = (files) => {
    const transfer = new DataTransfer();
    for (const file of files) transfer.items.add(file);
    return transfer;
  };

  const attachSharedFiles = (files) => {
    const composer = shareComposer();
    if (!composer || !composer.input) return false;
    try {
      // 与用户在选择器里选中文件等效：给隐藏 file input 赋 FileList 并触发 change。
      composer.input.files = shareTransfer(files).files;
      composer.input.dispatchEvent(new Event('change', { bubbles: true }));
      return true;
    } catch (error) {
      post('app.log', { message: 'share attach input failed: ' + error });
      try {
        document.dispatchEvent(new DragEvent('drop', { dataTransfer: shareTransfer(files), bubbles: true, cancelable: true }));
        return true;
      } catch (dropError) {
        post('app.log', { message: 'share attach drop failed: ' + dropError });
        return false;
      }
    }
  };

  const readSharedFiles = async (items) => {
    const files = [];
    let failed = 0;
    for (const item of items || []) {
      try {
        const response = await fetch(item.url, { cache: 'no-store' });
        if (!response.ok) throw new Error('HTTP ' + response.status);
        const blob = await response.blob();
        files.push(new File([blob], item.name || 'shared', { type: item.mime || blob.type || 'application/octet-stream' }));
      } catch (error) {
        failed += 1;
        post('app.log', { message: 'share read failed: ' + (item && item.name) + ' ' + error });
        try { window.DsNative.toast('读取分享文件失败：' + ((item && item.name) || '')); } catch (ignored) {}
      }
    }
    return { files: files, failed: failed };
  };

  const shareToast = (message) => {
    try {
      if (typeof window.__dsShowToast === 'function') {
        window.__dsShowToast(message);
        return;
      }
    } catch (error) {}
    try { window.DsNative.toast(message); } catch (error) {}
  };

  const applyShare = async (job) => {
    const read = await job.files;
    const files = read.files;
    const failed = read.failed;
    const text = typeof job.text === 'string' ? job.text : '';
    const needsKey = files.length > 0;
    if (files.length === 0 && !text.trim()) {
      post('app.log', { message: 'share empty: failed=' + failed });
      return;
    }
    let keyPrompted = false;
    // 没有 API Key 时先等用户完成设置，避免附件被 ensureApiKey 拦截后丢失。
    while (!shareReady(needsKey)) {
      if (needsKey && !keyPrompted && shareComposer()) {
        keyPrompted = true;
        try { if (window.__dsOpenSettings) window.__dsOpenSettings('data'); } catch (error) {}
        shareToast('请先填写 API Key，分享的文件会自动加入输入框');
      }
      await shareWait(300);
    }
    await shareWait(300);
    const composer = shareComposer();
    if (!composer) {
      post('app.log', { message: 'share composer unavailable' });
      return;
    }
    let accepted = 0;
    if (files.length > 0) {
      const before = countDraftFiles();
      attachSharedFiles(files);
      for (let i = 0; i < 12; i += 1) {
        await shareWait(100);
        const now = countDraftFiles();
        if (now > before) {
          accepted = Math.min(files.length, now - before);
          if (now >= before + files.length) break;
        }
      }
      post('app.log', { message: 'share attach: accepted=' + accepted + ' of ' + files.length });
    }
    if (text.trim()) {
      const target = shareComposer() || composer;
      const current = target.textarea.value || '';
      const next = current.trim() ? current.replace(/\s+$/, '') + '\n' + text : text;
      setComposerText(target.textarea, next);
    }
    let message = '';
    if (accepted > 0 && text.trim()) {
      message = '已添加 ' + accepted + ' 个分享文件和分享文本到输入框';
    } else if (accepted > 0) {
      message = '已添加 ' + accepted + ' 个分享文件到输入框';
    } else if (text.trim()) {
      message = '已填入分享文本';
    }
    const notes = [];
    if (files.length - accepted > 0) notes.push((files.length - accepted) + ' 个文件未添加');
    if (failed > 0) notes.push(failed + ' 个文件读取失败');
    if (message && notes.length > 0) message += '；' + notes.join('，');
    if (message) shareToast(message);
    post('app.log', { message: 'share applied: accepted=' + accepted + '/' + files.length + ' failed=' + failed + ' text=' + (text ? 'yes' : 'no') });
  };

  const pumpShare = async () => {
    if (shareBusy) return;
    shareBusy = true;
    try {
      while (shareQueue.length > 0) {
        await applyShare(shareQueue[0]);
        shareQueue.shift();
      }
    } catch (error) {
      post('app.log', { message: 'share pump failed: ' + error });
      shareQueue.shift();
    } finally {
      shareBusy = false;
    }
    if (shareQueue.length > 0) pumpShare();
  };

  window.__dsReceiveShare = (raw) => {
    let data;
    try { data = typeof raw === 'string' ? JSON.parse(raw) : raw; } catch (error) { return false; }
    if (!data || typeof data !== 'object') return false;
    // 立即开始读取文件内容，避免原生侧后续分享覆盖 URI 映射；排队等待应用就绪后再注入。
    const job = { text: typeof data.text === 'string' ? data.text : '', files: readSharedFiles(data.files) };
    shareQueue.push(job);
    pumpShare();
    return true;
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
