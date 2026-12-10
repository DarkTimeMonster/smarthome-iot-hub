// SmartHome IoT Hub client: Cookie-backed UI preferences (sh_prefs), API helper, Toasts, SignalR & Alerts
window.SmartHome = (function () {
  const listeners = {};
  let connection = null;
  let cachedPrefs = null;

  function on(event, cb) {
    if (!listeners[event]) listeners[event] = [];
    listeners[event].push(cb);
  }

  function emit(event, payload) {
    (listeners[event] || []).forEach(fn => {
      try { fn(payload); } catch (e) { console.error(e); }
    });
  }

  function readCookie(name) {
    const match = document.cookie.match(new RegExp('(?:^|; )' + name + '=([^;]*)'));
    return match ? decodeURIComponent(match[1]) : null;
  }

  function getPrefs() {
    if (cachedPrefs) return cachedPrefs;
    const raw = readCookie('sh_prefs');
    if (raw) {
      try { cachedPrefs = JSON.parse(raw); return cachedPrefs; } catch { }
    }
    cachedPrefs = {
      theme: document.documentElement.getAttribute('data-theme') || 'dark',
      sidebarCollapsed: false,
      compactCards: false,
      defaultRoomId: null,
      energyPeriodHours: 24,
      notificationsEnabled: true,
      securityAlertsOnly: false,
      lastNotifReadAt: null
    };
    return cachedPrefs;
  }

  async function savePrefs(partial) {
    const merged = { ...getPrefs(), ...partial };
    cachedPrefs = merged;
    // Update client cookie immediately for instant zero-lag UX
    document.cookie = 'sh_prefs=' + encodeURIComponent(JSON.stringify(merged)) + '; path=/; max-age=31536000; SameSite=Lax';
    if (document.body.dataset.authenticated === 'true') {
      try {
        cachedPrefs = await api('/api/preferences', { method: 'PUT', body: merged });
      } catch { }
    }
    return cachedPrefs;
  }

  function renderThemeIcon(theme) {
    const btn = document.getElementById('themeToggleBtn');
    if (!btn) return;
    btn.title = theme === 'dark' ? 'Переключить на светлую тему (Cookie)' : 'Переключить на темную тему (Cookie)';
    btn.innerHTML = theme === 'dark'
      ? '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="5"/><path d="M12 1v2M12 21v2M4.22 4.22l1.42 1.42M18.36 18.36l1.42 1.42M1 12h2M21 12h2M4.22 19.78l1.42-1.42M18.36 5.64l1.42-1.42"/></svg>'
      : '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z"/></svg>';
  }

  async function toggleTheme() {
    const cur = document.documentElement.getAttribute('data-theme') || 'dark';
    const next = cur === 'dark' ? 'light' : 'dark';
    document.documentElement.setAttribute('data-theme', next);
    renderThemeIcon(next);
    await savePrefs({ theme: next });
    emit('themeChanged', next);
  }

  async function api(url, options = {}) {
    const opts = {
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', ...(options.headers || {}) },
      ...options
    };
    if (opts.body && typeof opts.body !== 'string') {
      opts.body = JSON.stringify(opts.body);
    }
    const resp = await fetch(url, opts);
    const text = await resp.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { data = text; }
    if (!resp.ok) {
      const msg = (data && (data.error || data.message || data.title)) || `Ошибка HTTP ${resp.status}`;
      const err = new Error(msg);
      err.status = resp.status;
      err.data = data;
      throw err;
    }
    return data;
  }

  function toast(title, message = '', type = 'info') {
    const stack = document.getElementById('shToastStack');
    if (!stack) return;
    const el = document.createElement('div');
    el.className = `sh-toast ${type}`;
    el.innerHTML = `<div style="font-weight:700;font-size:13px;">${esc(title)}</div>${message ? `<div style="font-size:12px;color:var(--text-muted);margin-top:3px;">${esc(message)}</div>` : ''}`;
    stack.appendChild(el);
    setTimeout(() => {
      el.style.opacity = '0';
      el.style.transform = 'translateX(24px)';
      el.style.transition = 'all .25s ease';
      setTimeout(() => el.remove(), 260);
    }, 4500);
  }

  // In-app site modal confirm/alert (completely replaces native browser confirm/alert)
  let activeDialogResolve = null;
  function showDialog(message, opts = {}) {
    return new Promise((resolve) => {
      const modal = document.getElementById('shDialogModal');
      if (!modal) { resolve(true); return; }

      if (activeDialogResolve) {
        const prev = activeDialogResolve;
        activeDialogResolve = null;
        prev(false);
      }
      activeDialogResolve = resolve;

      const isAlert = !!opts.isAlert;
      const isDanger = !!opts.danger;
      const isWarning = !!opts.warning;

      const titleEl = document.getElementById('shDialogTitle');
      const msgEl = document.getElementById('shDialogMessage');
      const iconEl = document.getElementById('shDialogIcon');
      const okBtn = document.getElementById('shDialogOkBtn');
      const cancelBtn = document.getElementById('shDialogCancelBtn');
      const closeBtn = document.getElementById('shDialogCloseBtn');

      titleEl.textContent = opts.title || (isAlert ? 'Уведомление' : 'Подтверждение действия');
      msgEl.textContent = message || '';

      iconEl.className = 'sh-dialog-icon' + (isDanger ? ' danger' : (isWarning ? ' warning' : ''));
      iconEl.textContent = opts.icon || (isDanger ? '!' : (isWarning ? '⚠' : (isAlert ? 'i' : '?')));

      okBtn.textContent = opts.confirmText || (isAlert ? 'Понятно' : (isDanger ? 'Удалить' : 'Подтвердить'));
      okBtn.className = 'sh-btn ' + (isDanger ? 'sh-btn-danger' : 'sh-btn-primary');

      cancelBtn.textContent = opts.cancelText || 'Отмена';
      cancelBtn.style.display = isAlert ? 'none' : '';

      const finish = (result) => {
        modal.classList.remove('open');
        document.removeEventListener('keydown', onKey);
        modal.removeEventListener('click', onBackdrop);
        okBtn.onclick = null;
        cancelBtn.onclick = null;
        closeBtn.onclick = null;
        const r = activeDialogResolve;
        activeDialogResolve = null;
        if (r) r(result);
      };

      const onKey = (e) => {
        if (e.key === 'Escape') { e.preventDefault(); finish(false); }
        else if (e.key === 'Enter' && modal.classList.contains('open')) { e.preventDefault(); finish(true); }
      };
      const onBackdrop = (e) => {
        if (e.target === modal) finish(false);
      };

      okBtn.onclick = () => finish(true);
      cancelBtn.onclick = () => finish(false);
      closeBtn.onclick = () => finish(false);
      document.addEventListener('keydown', onKey);
      modal.addEventListener('click', onBackdrop);

      modal.classList.add('open');
      setTimeout(() => okBtn.focus(), 30);
    });
  }

  function confirmDialog(message, opts = {}) {
    return showDialog(message, { ...opts, isAlert: false });
  }

  function alertDialog(message, opts = {}) {
    return showDialog(message, { ...opts, isAlert: true });
  }

  function stepNumber(inputOrId, delta, decimals = null) {
    const inp = typeof inputOrId === 'string' ? document.getElementById(inputOrId) : inputOrId;
    if (!inp) return;
    const min = inp.min !== '' ? Number(inp.min) : -Infinity;
    const max = inp.max !== '' ? Number(inp.max) : Infinity;
    const raw = String(inp.value ?? '').replace(',', '.');
    const cur = raw === '' || Number.isNaN(Number(raw)) ? (Number.isFinite(min) ? min : 0) : Number(raw);
    let next = Math.min(max, Math.max(min, cur + Number(delta)));
    const dec = decimals !== null ? decimals : (String(delta).includes('.') ? String(delta).split('.')[1].length : 0);
    next = Number(next.toFixed(dec));
    inp.value = dec > 0 ? next.toFixed(dec) : String(next);
    inp.dispatchEvent(new Event('input', { bubbles: true }));
    inp.dispatchEvent(new Event('change', { bubbles: true }));
  }

  function sourceProtoRu(proto) {
    return ({
      HttpPoll: '🌐 Интернет / Погода',
      MQTT: '📡 Умный дом (MQTT)',
      Webhook: '📶 Wi-Fi / ESP32',
      BLE: '🔵 Bluetooth',
      Bluetooth: '🔵 Bluetooth'
    })[proto] || proto;
  }

  function esc(str) {
    if (str === null || str === undefined) return '';
    return String(str)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function fmtTime(iso) {
    if (!iso) return '—';
    const d = new Date(iso);
    return d.toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' });
  }

  function fmtBytes(bytes) {
    if (!bytes || bytes < 1024) return `${bytes || 0} Б`;
    if (bytes < 1048576) return `${(bytes / 1024).toFixed(1)} КБ`;
    return `${(bytes / 1048576).toFixed(2)} МБ`;
  }

  function categoryRu(cat) {
    return ({
      Lighting: 'Освещение',
      Climate: 'Климат',
      Security: 'Охрана',
      Lock: 'Умный замок',
      Appliance: 'Бытовая техника',
      Outlet: 'Умная розетка'
    })[cat] || cat;
  }

  function sensorTypeRu(t) {
    return ({
      Temperature: 'Температура',
      Humidity: 'Влажность',
      Luminance: 'Освещенность',
      Motion: 'Движение',
      DoorContact: 'Дверь (контакт)',
      WindowContact: 'Окно (контакт)',
      PowerMeter: 'Счетчик энергии'
    })[t] || t;
  }

  function roleRu(r) {
    return ({
      Admin: 'Владелец (Админ)',
      FamilyMember: 'Член семьи'
    })[r] || r;
  }

  function severityClass(sev) {
    if (sev === 'Critical') return 'sh-pill-danger';
    if (sev === 'Warning') return 'sh-pill-warning';
    return 'sh-pill-accent';
  }

  // Alerts loaded from single system_events table + Cookie read marker
  async function refreshNotifications() {
    try {
      const data = await api('/api/notifications');
      const badge = document.getElementById('notifBadge');
      if (badge) {
        badge.textContent = data.unreadCount;
        badge.style.display = data.unreadCount > 0 ? 'flex' : 'none';
      }
      const listEl = document.getElementById('notifList');
      if (listEl) {
        if (!data.items || data.items.length === 0) {
          listEl.innerHTML = '<div style="padding:18px;text-align:center;color:var(--text-muted);">Нет новых уведомлений</div>';
        } else {
          listEl.innerHTML = data.items.slice(0, 15).map(n => `
            <div class="sh-notif-item ${n.isRead ? '' : 'unread'}">
              <div style="display:flex;justify-content:space-between;gap:8px;align-items:center;">
                <strong style="font-size:12.5px;">${esc(n.title)}</strong>
                <span class="sh-pill ${severityClass(n.severity)}" style="padding:2px 7px;font-size:10px;">${esc(n.severity)}</span>
              </div>
              <div style="font-size:12px;color:var(--text-muted);margin-top:3px;">${esc(n.message)}</div>
              <div style="font-size:10.5px;color:var(--text-muted);margin-top:4px;">${fmtTime(n.createdAt)}</div>
            </div>`).join('');
        }
      }
    } catch { }
  }

  async function markAllNotifsRead() {
    await api('/api/notifications/read-all', { method: 'POST' });
    cachedPrefs = null;
    refreshNotifications();
  }

  async function refreshSecurityPill() {
    try {
      const st = await api('/api/security');
      updateSecurityPill(st);
    } catch { }
  }

  function updateSecurityPill(st) {
    const el = document.getElementById('topbarSecurityPill');
    if (!el || !st) return;
    el.className = 'sh-pill d-none d-lg-inline-flex ' + (st.isArmed ? 'sh-pill-danger' : 'sh-pill-success');
    el.innerHTML = `<span class="sh-dot ${st.isArmed ? 'sh-dot-pulse' : ''}"></span> ${esc(st.mode || (st.isArmed ? 'Под охраной' : 'Снято с охраны'))}`;
  }

  async function refreshMqttPill() {
    const el = document.getElementById('topbarMqttPill');
    if (!el) return;
    try {
      const st = await api('/api/hub/mqtt-status');
      if (!st.enabled) {
        el.className = 'sh-pill d-none d-xl-inline-flex';
        el.innerHTML = '<span class="sh-dot"></span> MQTT: выкл';
      } else if (st.connected) {
        el.className = 'sh-pill sh-pill-success d-none d-xl-inline-flex';
        el.innerHTML = `<span class="sh-dot sh-dot-pulse"></span> MQTT: ${esc(st.broker)}`;
      } else {
        el.className = 'sh-pill sh-pill-danger d-none d-xl-inline-flex';
        el.innerHTML = '<span class="sh-dot"></span> MQTT: нет связи';
      }
    } catch { }
  }

  function startSignalR() {
    if (typeof signalR === 'undefined') return;
    const pill = document.getElementById('signalrStatusPill');
    connection = new signalR.HubConnectionBuilder()
      .withUrl('/hubs/smarthome')
      .withAutomaticReconnect([0, 2000, 5000, 10000])
      .build();

    const setStatus = (online) => {
      if (!pill) return;
      pill.className = 'sh-pill d-none d-md-inline-flex ' + (online ? 'sh-pill-success' : 'sh-pill-warning');
      pill.innerHTML = `<span class="sh-dot ${online ? 'sh-dot-pulse' : ''}"></span> ${online ? 'Онлайн (SignalR)' : 'Переподключение...'}`;
    };

    connection.on('DeviceUpdated', (d) => emit('deviceUpdated', d));
    connection.on('SensorUpdated', (s) => emit('sensorUpdated', s));
    connection.on('SecurityUpdated', (st) => {
      updateSecurityPill(st);
      emit('securityUpdated', st);
    });
    connection.on('ScenarioTrace', (trace) => {
      emit('scenarioTrace', trace);
      toast(`Сценарий «${trace.scenarioName}»`, trace.summary, trace.success ? 'success' : 'warning');
    });
    connection.on('EventCreated', (ev) => {
      emit('eventCreated', ev);
      if (ev.notified) {
        refreshNotifications();
        if (ev.severity === 'Critical') {
          toast(ev.title, ev.message, 'danger');
        }
      }
    });

    connection.onreconnecting(() => setStatus(false));
    connection.onreconnected(() => setStatus(true));
    connection.onclose(() => setStatus(false));

    connection.start().then(() => setStatus(true)).catch(() => setStatus(false));
  }

  async function openPhoneQrModal() {
    const modal = document.getElementById('phoneQrModal');
    if (!modal) return;
    modal.classList.add('open');
    try {
      const info = await api('/api/hub/network-info');
      const qrEl = document.getElementById('globalQrContainer');
      if (qrEl && info.qrSvg) qrEl.innerHTML = info.qrSvg;
      const inp = document.getElementById('globalLanUrlInput');
      if (inp) inp.value = info.primaryLanUrl;
    } catch { }
  }

  function closePhoneQrModal() {
    document.getElementById('phoneQrModal')?.classList.remove('open');
  }

  function copyGlobalLanUrl() {
    const inp = document.getElementById('globalLanUrlInput');
    if (!inp) return;
    navigator.clipboard?.writeText(inp.value);
    toast('Ссылка скопирована', inp.value, 'success');
  }

  function setMobileMenu(open) {
    document.getElementById('shSidebar')?.classList.toggle('open', open);
    document.getElementById('shSidebarBackdrop')?.classList.toggle('open', open);
  }

  document.addEventListener('DOMContentLoaded', () => {
    const theme = document.documentElement.getAttribute('data-theme') || getPrefs().theme || 'dark';
    document.documentElement.setAttribute('data-theme', theme);
    renderThemeIcon(theme);

    document.getElementById('themeToggleBtn')?.addEventListener('click', toggleTheme);
    const toggleDrawer = () => {
      const isOpen = document.getElementById('shSidebar')?.classList.contains('open');
      setMobileMenu(!isOpen);
    };
    document.getElementById('mobileMenuBtn')?.addEventListener('click', toggleDrawer);
    document.getElementById('mobileBottomMenuBtn')?.addEventListener('click', toggleDrawer);
    document.getElementById('shSidebarBackdrop')?.addEventListener('click', () => setMobileMenu(false));

    const bellBtn = document.getElementById('notifBellBtn');
    const notifMenu = document.getElementById('notifMenu');

    // Auto-sync user's browser timezone offset to server so scheduled scenarios fire on user's local clock (not Render UTC!)
    if (document.getElementById('signalrStatusPill')) {
      const offsetMinutes = -new Date().getTimezoneOffset();
      api('/api/hub/timezone', { method: 'POST', body: { offsetMinutes } }).catch(() => { });
    }
    if (bellBtn && notifMenu) {
      bellBtn.addEventListener('click', (e) => {
        e.stopPropagation();
        notifMenu.classList.toggle('open');
      });
      document.addEventListener('click', (e) => {
        if (!notifMenu.contains(e.target) && e.target !== bellBtn) notifMenu.classList.remove('open');
      });
    }

    if (document.body.dataset.authenticated === 'true') {
      refreshNotifications();
      refreshSecurityPill();
      refreshMqttPill();
      startSignalR();
    }
  });

  return {
    api, toast, confirm: confirmDialog, alert: alertDialog, stepNumber,
    esc, fmtTime, fmtBytes, on, emit,
    getPrefs, savePrefs,
    categoryRu, sensorTypeRu, sourceProtoRu, roleRu, severityClass,
    toggleTheme, refreshNotifications, markAllNotifsRead, refreshMqttPill,
    openPhoneQrModal, closePhoneQrModal, copyGlobalLanUrl, setMobileMenu
  };
})();
