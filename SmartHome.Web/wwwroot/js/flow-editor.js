// Node-RED / Home Assistant Visual Flow Builder for SmartHome IoT Hub
window.FlowEditor = (function () {
  const NODE_DEFS = {
    trigger_manual:   { cat: 'Триггеры', title: 'Ручной запуск',        color: '#2563eb', hasIn: false, outs: ['out'],            defaults: {} },
    trigger_schedule: { cat: 'Триггеры', title: 'Расписание (HH:mm)',   color: '#0284c7', hasIn: false, outs: ['out'],            defaults: { time: '08:00', days: 'Пн-Вс' } },
    trigger_sensor:   { cat: 'Триггеры', title: 'Событие датчика',      color: '#0ea5e9', hasIn: false, outs: ['out'],            defaults: { sensorId: null, operator: '>=', threshold: 1 } },
    trigger_security: { cat: 'Триггеры', title: 'Событие охраны',       color: '#4f46e5', hasIn: false, outs: ['out'],            defaults: {} },

    cond_threshold:   { cat: 'Условия и логика', title: 'Порог датчика',     color: '#d97706', hasIn: true, outs: ['true', 'false'], defaults: { sensorId: null, operator: '<', threshold: 150 } },
    cond_time_range:  { cat: 'Условия и логика', title: 'Интервал времени',  color: '#ea580c', hasIn: true, outs: ['true', 'false'], defaults: { from: '18:00', to: '07:00' } },
    logic_and:        { cat: 'Условия и логика', title: 'Логическое И',      color: '#7c3aed', hasIn: true, outs: ['out'],           defaults: {} },
    logic_or:         { cat: 'Условия и логика', title: 'Логическое ИЛИ',    color: '#9333ea', hasIn: true, outs: ['out'],           defaults: {} },
    logic_delay:      { cat: 'Условия и логика', title: 'Задержка (мс)',     color: '#6366f1', hasIn: true, outs: ['out'],           defaults: { delayMs: 300 } },

    action_light:     { cat: 'Действия', title: 'Освещение',            color: '#10b981', hasIn: true, outs: ['out'],            defaults: { deviceId: null, command: 'turn_on', brightness: 80, colorTemp: 4000, colorHex: '#FFF3D6' } },
    action_climate:   { cat: 'Действия', title: 'Климат',               color: '#059669', hasIn: true, outs: ['out'],            defaults: { deviceId: null, targetTemp: 22.0, mode: 'Auto' } },
    action_device:    { cat: 'Действия', title: 'Устройство / Розетка', color: '#0d9488', hasIn: true, outs: ['out'],            defaults: { deviceId: null, command: 'turn_on' } },
    action_lock:      { cat: 'Действия', title: 'Умный замок',          color: '#dc2626', hasIn: true, outs: ['out'],            defaults: { deviceId: null, locked: true } },
    action_security:  { cat: 'Действия', title: 'Режим охраны',         color: '#e11d48', hasIn: true, outs: ['out'],            defaults: { armed: true, mode: 'Полная охрана' } },
    action_notify:    { cat: 'Действия', title: 'Уведомление',          color: '#db2777', hasIn: true, outs: ['out'],            defaults: { title: 'Событие автоматизации', message: 'Сценарий выполнен успешно.', severity: 'Info' } },
    action_log:       { cat: 'Действия', title: 'Запись в журнал',      color: '#475569', hasIn: true, outs: ['out'],            defaults: { title: 'Событие потока', message: 'Узел журнала выполнен.' } }
  };

  let state = {
    scenarios: [],
    devices: [],
    sensors: [],
    current: null,
    graph: { nodes: [], edges: [] },
    selectedNodeId: null,
    scale: 1,
    panX: 0,
    panY: 0,
    draggingNode: null,
    connecting: null, // { sourceId, sourcePort, startX, startY, curX, curY }
    panning: null,
    traceByNode: {},
    activeEdgeIds: new Set(),
    lastTraceKey: null,
    traceTimers: [],
    isDirty: false,
    tzLabel: ''
  };

  const els = {};

  function defaultSoonTime(addMinutes = 2) {
    const d = new Date(Date.now() + addMinutes * 60000);
    return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
  }

  function markDirty(dirty = true) {
    state.isDirty = !!dirty;
    if (els.saveBtn) {
      els.saveBtn.textContent = state.isDirty ? '💾 Сохранить *' : '💾 Сохранить';
    }
  }

  async function syncAndShowClock() {
    const offsetMinutes = -new Date().getTimezoneOffset();
    const utcSign = offsetMinutes >= 0 ? '+' : '';
    const utcH = Math.round(offsetMinutes / 60);
    state.tzLabel = `UTC${utcSign}${utcH}`;
    try {
      await SmartHome.api('/api/hub/timezone', { method: 'POST', body: { offsetMinutes } });
    } catch { }
    const updateClock = () => {
      if (!els.clockPill) return;
      const now = new Date();
      const hhmm = `${String(now.getHours()).padStart(2, '0')}:${String(now.getMinutes()).padStart(2, '0')}`;
      els.clockPill.textContent = `⏰ ${hhmm} (${state.tzLabel})`;
    };
    updateClock();
    setInterval(updateClock, 15000);
  }

  async function init() {
    els.scenarioSelect = document.getElementById('nrScenarioSelect');
    els.palette = document.getElementById('nrPaletteBody');
    els.canvasWrap = document.getElementById('nrCanvasWrap');
    els.stage = document.getElementById('nrStage');
    els.svg = document.getElementById('nrSvgLayer');
    els.nodesLayer = document.getElementById('nrNodesLayer');
    els.inspector = document.getElementById('nrInspectorBody');
    els.inspectorTitle = document.getElementById('nrInspectorTitle');
    els.traceList = document.getElementById('nrTraceList');
    els.traceSummary = document.getElementById('nrTraceSummary');
    els.enableToggle = document.getElementById('nrEnableToggle');
    els.zoomLabel = document.getElementById('nrZoomLabel');
    els.saveBtn = document.getElementById('nrSaveBtn');
    els.clockPill = document.getElementById('nrClockPill');

    renderPalette();
    bindCanvasEvents();
    bindToolbarEvents();
    syncAndShowClock();

    // Listen for live traces triggered via schedule or sensors — update dropdown WITHOUT wiping unsaved edits!
    SmartHome.on('scenarioTrace', (trace) => {
      if (state.current && trace.scenarioId === state.current.id) {
        animateTrace(trace);
      }
      refreshScenarioListKeepEditor(state.current?.id);
    });

    await loadCatalogs();
    await loadScenarios();
  }

  async function loadCatalogs() {
    const [devices, sensors] = await Promise.all([
      SmartHome.api('/api/devices'),
      SmartHome.api('/api/sensors')
    ]);
    state.devices = devices || [];
    state.sensors = sensors || [];
  }

  function renderScenarioDropdown(activeId) {
    const isDraft = state.current && !state.current.id;
    let html = '';
    if (isDraft) {
      html += `<option value="" selected>✎ ${SmartHome.esc(state.current.name || 'Новый сценарий')} (черновик)</option>`;
    }
    if (!state.scenarios.length && !isDraft) {
      html = '<option value="">Нет сохраненных сценариев</option>';
    } else {
      html += state.scenarios.map(s => {
        const schedTag = s.scheduleTime ? ` • ⏰ ${SmartHome.esc(s.scheduleTime)}` : '';
        return `<option value="${s.id}" ${!isDraft && Number(activeId) === s.id ? 'selected' : ''}>${s.isEnabled ? '●' : '○'} ${SmartHome.esc(s.name)}${schedTag} (${s.executionCount} зап.)</option>`;
      }).join('');
    }
    els.scenarioSelect.innerHTML = html;
  }

  async function refreshScenarioListKeepEditor(activeId = null) {
    try {
      state.scenarios = await SmartHome.api('/api/scenarios');
      const targetId = activeId ?? state.current?.id;
      const fresh = state.scenarios.find(s => s.id === Number(targetId));
      if (fresh && state.current && state.current.id === fresh.id) {
        state.current.executionCount = fresh.executionCount;
        state.current.lastStatus = fresh.lastStatus;
        state.current.isEnabled = fresh.isEnabled;
      }
      renderScenarioDropdown(targetId);
    } catch { }
  }

  function createDraftScenario(scheduled = false) {
    const soon = defaultSoonTime(2);
    const firstDev = state.devices[0] || null;
    state.current = {
      id: null,
      name: scheduled ? `По времени (${soon})` : 'Новый сценарий',
      description: scheduled ? 'Автоматическое выполнение по расписанию' : 'Пользовательский сценарий автоматизации',
      triggerType: scheduled ? 'Schedule' : 'Manual',
      scheduleTime: scheduled ? soon : null,
      isEnabled: true,
      executionCount: 0,
      lastStatus: 'Черновик (нажмите Сохранить)'
    };

    const triggerNode = scheduled
      ? { id: 'n1', type: 'trigger_schedule', label: 'По расписанию', x: 60, y: 120, config: { time: soon } }
      : { id: 'n1', type: 'trigger_manual', label: 'Ручной запуск', x: 60, y: 120, config: {} };

    const actionNode = firstDev
      ? { id: 'n2', type: 'action_device', label: firstDev.name, x: 350, y: 120, config: { deviceId: firstDev.id, command: 'turn_on' } }
      : { id: 'n2', type: 'action_notify', label: 'Уведомление', x: 350, y: 120, config: { title: 'Сценарий выполнен', message: 'Поток успешно отработал.', severity: 'Info' } };

    state.graph = {
      nodes: [triggerNode, actionNode],
      edges: [{ id: 'e1', source: 'n1', sourcePort: 'out', target: 'n2' }]
    };
    state.selectedNodeId = scheduled ? 'n1' : null;
    state.traceByNode = {};
    state.activeEdgeIds = new Set();
    if (els.enableToggle) els.enableToggle.checked = true;
    markDirty(true);
    renderScenarioDropdown(null);
    fitView();
    renderAll();
  }

  async function loadScenarios(selectId = null) {
    state.scenarios = await SmartHome.api('/api/scenarios');
    if (!state.scenarios.length) {
      createDraftScenario(true);
      return;
    }

    const targetId = selectId || state.current?.id || state.scenarios[0]?.id;
    const found = state.scenarios.find(s => s.id === Number(targetId)) || state.scenarios[0];
    if (found) {
      loadScenarioIntoEditor(found);
      renderScenarioDropdown(found.id);
    }
  }

  function loadScenarioIntoEditor(sc) {
    state.current = { ...sc };
    state.selectedNodeId = null;
    state.traceByNode = {};
    state.activeEdgeIds = new Set();
    try {
      const parsed = JSON.parse(sc.flowGraphJson || '{"nodes":[],"edges":[]}');
      state.graph = {
        nodes: Array.isArray(parsed.nodes) ? parsed.nodes.map(normalizeNode) : [],
        edges: Array.isArray(parsed.edges) ? parsed.edges.map(normalizeEdge) : []
      };
    } catch {
      state.graph = { nodes: [], edges: [] };
    }
    if (els.enableToggle) els.enableToggle.checked = !!sc.isEnabled;
    markDirty(false);
    fitView();
    renderAll();
  }

  function normalizeNode(n) {
    return {
      id: n.id || n.Id || ('n_' + Math.random().toString(36).slice(2, 7)),
      type: n.type || n.Type || 'action_log',
      label: n.label || n.Label || 'Узел',
      x: Number(n.x ?? n.X ?? 80),
      y: Number(n.y ?? n.Y ?? 80),
      config: { ...(n.config || n.Config || {}) }
    };
  }

  function normalizeEdge(e) {
    return {
      id: e.id || e.Id || ('e_' + Math.random().toString(36).slice(2, 7)),
      source: e.source || e.Source,
      sourcePort: e.sourcePort || e.SourcePort || 'out',
      target: e.target || e.Target
    };
  }

  function renderPalette() {
    const groups = {};
    Object.entries(NODE_DEFS).forEach(([type, def]) => {
      if (!groups[def.cat]) groups[def.cat] = [];
      groups[def.cat].push({ type, ...def });
    });

    els.palette.innerHTML = Object.entries(groups).map(([cat, items]) => `
      <div class="nr-palette-cat">${SmartHome.esc(cat)}</div>
      ${items.map(it => `
        <div class="nr-palette-item" draggable="true" data-node-type="${it.type}" title="Перетащите на холст или нажмите для добавления">
          <span class="nr-palette-swatch" style="background:${it.color}"></span>
          <span>${SmartHome.esc(it.title)}</span>
        </div>`).join('')}
    `).join('');

    els.palette.querySelectorAll('.nr-palette-item').forEach(el => {
      el.addEventListener('dragstart', (e) => {
        e.dataTransfer.setData('text/plain', el.dataset.nodeType);
      });
      el.addEventListener('click', () => {
        addNode(el.dataset.nodeType, (140 - state.panX) / state.scale + Math.random() * 80, (120 - state.panY) / state.scale + Math.random() * 60);
      });
    });
  }

  function addNode(type, x, y) {
    const def = NODE_DEFS[type];
    if (!def) return;
    const cfg = { ...def.defaults };
    if (type === 'trigger_schedule') {
      cfg.time = defaultSoonTime(2);
      if (state.current) {
        state.current.triggerType = 'Schedule';
        state.current.scheduleTime = cfg.time;
      }
    }
    // Auto-select first matching device/sensor for convenience
    if ('sensorId' in cfg && !cfg.sensorId && state.sensors.length > 0) cfg.sensorId = state.sensors[0].id;
    if ('deviceId' in cfg && !cfg.deviceId && state.devices.length > 0) {
      const preferred =
        type === 'action_light' ? state.devices.find(d => d.category === 'Lighting') :
        type === 'action_climate' ? state.devices.find(d => d.category === 'Climate') :
        type === 'action_lock' ? state.devices.find(d => d.category === 'Lock') :
        state.devices[0];
      cfg.deviceId = (preferred || state.devices[0]).id;
    }

    const node = {
      id: 'n' + Date.now().toString(36).slice(-4) + Math.random().toString(36).slice(2, 4),
      type,
      label: def.title,
      x: Math.max(20, Math.round(x / 20) * 20),
      y: Math.max(20, Math.round(y / 20) * 20),
      config: cfg
    };
    state.graph.nodes.push(node);
    state.selectedNodeId = node.id;
    markDirty(true);
    renderAll();
  }

  function deleteNode(nodeId) {
    state.graph.nodes = state.graph.nodes.filter(n => n.id !== nodeId);
    state.graph.edges = state.graph.edges.filter(e => e.source !== nodeId && e.target !== nodeId);
    if (state.selectedNodeId === nodeId) state.selectedNodeId = null;
    markDirty(true);
    renderAll();
  }

  function addEdgeBetween(sourceId, sourcePort, targetId) {
    if (!sourceId || !targetId || sourceId === targetId) return false;
    const exists = state.graph.edges.some(ed =>
      ed.source === sourceId && ed.sourcePort === sourcePort && ed.target === targetId);
    if (exists) return false;
    state.graph.edges.push({
      id: 'e' + Date.now().toString(36).slice(-4) + Math.random().toString(36).slice(2, 4),
      source: sourceId,
      sourcePort: sourcePort || 'out',
      target: targetId
    });
    markDirty(true);
    return true;
  }

  function nodeSubtitle(node) {
    const c = node.config || {};
    const devName = (id) => (state.devices.find(d => d.id === Number(id))?.name) || (id ? `Устройство #${id}` : 'Не выбрано');
    const senName = (id) => (state.sensors.find(s => s.id === Number(id))?.name) || (id ? `Датчик #${id}` : 'Не выбран');
    switch (node.type) {
      case 'trigger_manual': return 'Запуск по нажатию кнопки';
      case 'trigger_schedule': return `Время: ${c.time || '08:00'}`;
      case 'trigger_sensor': return `${senName(c.sensorId)} ${c.operator || '>='} ${c.threshold ?? 1}`;
      case 'trigger_security': return 'Событие охранного контура';
      case 'cond_threshold': return `${senName(c.sensorId)} ${c.operator || '<'} ${c.threshold ?? 0}`;
      case 'cond_time_range': return `Интервал ${c.from || '00:00'} — ${c.to || '23:59'}`;
      case 'logic_and': return 'Ожидание всех входов';
      case 'logic_or': return 'Любой активный вход';
      case 'logic_delay': return `Пауза ${c.delayMs ?? 300} мс`;
      case 'action_light': return `${devName(c.deviceId)} • ${c.command === 'turn_off' ? 'Выкл' : `Вкл ${c.brightness ?? 80}%`}`;
      case 'action_climate': return `${devName(c.deviceId)} • ${c.targetTemp ?? 22}°C (${c.mode || 'Auto'})`;
      case 'action_device': return `${devName(c.deviceId)} • ${c.command === 'turn_off' ? 'Выкл' : 'Вкл'}`;
      case 'action_lock': return `${devName(c.deviceId)} • ${String(c.locked) === 'false' ? 'Открыть' : 'Закрыть'}`;
      case 'action_security': return `${String(c.armed) === 'false' ? 'Снять' : 'На охрану'}: ${c.mode || ''}`;
      case 'action_notify': return c.title || 'Отправка уведомления';
      case 'action_log': return c.title || 'Запись в журнал';
      default: return node.type;
    }
  }

  function renderAll() {
    applyTransform();
    renderNodes();
    renderEdges();
    renderInspector();
  }

  function applyTransform() {
    els.stage.style.transform = `translate(${state.panX}px, ${state.panY}px) scale(${state.scale})`;
    if (els.zoomLabel) els.zoomLabel.textContent = Math.round(state.scale * 100) + '%';
  }

  function renderNodes() {
    els.nodesLayer.innerHTML = '';
    state.graph.nodes.forEach(node => {
      const def = NODE_DEFS[node.type] || { title: node.type, color: '#64748b', hasIn: true, outs: ['out'] };
      const trace = state.traceByNode[node.id];
      const div = document.createElement('div');
      div.className = 'nr-node' + (state.selectedNodeId === node.id ? ' selected' : '') + (trace ? ` trace-${trace.status}` : '');
      div.dataset.nodeId = node.id;
      div.style.left = node.x + 'px';
      div.style.top = node.y + 'px';

      let badgeHtml = '';
      if (trace) {
        const labelMap = { passed: '✓ ОК', true: '✓ ДА', false: '✗ НЕТ', error: '! ОШИБКА', skipped: 'пропущен' };
        badgeHtml = `<div class="nr-node-trace-badge ${trace.status}">${labelMap[trace.status] || trace.status}</div>`;
      }

      let portsHtml = '';
      if (def.hasIn) {
        portsHtml += `<div class="nr-port nr-port-in" data-port-dir="in" data-node-id="${node.id}" title="Вход"></div>`;
      }
      if (def.outs.length === 1) {
        portsHtml += `<div class="nr-port nr-port-out" data-port-dir="out" data-port-name="out" data-node-id="${node.id}" title="Выход — потяните к входу следующего узла"></div>`;
      } else if (def.outs.length === 2) {
        portsHtml += `
          <span class="nr-port-tag true">ДА</span>
          <div class="nr-port nr-port-true" data-port-dir="out" data-port-name="true" data-node-id="${node.id}" title="Выход ДА (истина)"></div>
          <span class="nr-port-tag false">НЕТ</span>
          <div class="nr-port nr-port-false" data-port-dir="out" data-port-name="false" data-node-id="${node.id}" title="Выход НЕТ (ложь)"></div>`;
      }

      div.innerHTML = `
        ${badgeHtml}
        <div class="nr-node-head" style="background:${def.color}">
          <span>${SmartHome.esc(def.title)}</span>
        </div>
        <div class="nr-node-body">
          <div class="nr-node-title">${SmartHome.esc(node.label)}</div>
          <div class="nr-node-sub">${SmartHome.esc(nodeSubtitle(node))}</div>
        </div>
        ${portsHtml}
      `;

      // Drag node (mouse + touch for phones/tablets)
      const startNodeDrag = (clientX, clientY, e) => {
        if (e.target.classList.contains('nr-port')) return;
        e.stopPropagation();
        state.selectedNodeId = node.id;
        state.draggingNode = {
          node,
          startMouseX: clientX,
          startMouseY: clientY,
          origX: node.x,
          origY: node.y
        };
        renderNodes();
        renderInspector();
      };
      div.addEventListener('mousedown', (e) => startNodeDrag(e.clientX, e.clientY, e));
      div.addEventListener('touchstart', (e) => {
        if (e.touches.length === 1) startNodeDrag(e.touches[0].clientX, e.touches[0].clientY, e);
      }, { passive: true });

      // Start wire connection from output port (mouse + touch)
      div.querySelectorAll('.nr-port[data-port-dir="out"]').forEach(port => {
        const startWire = (e) => {
          e.stopPropagation();
          const pt = getPortCoords(node.id, port.dataset.portName, 'out');
          state.connecting = {
            sourceId: node.id,
            sourcePort: port.dataset.portName,
            startX: pt.x,
            startY: pt.y,
            curX: pt.x,
            curY: pt.y
          };
        };
        port.addEventListener('mousedown', startWire);
        port.addEventListener('touchstart', startWire, { passive: true });
      });

      // Finish wire connection on input port (or anywhere on target node!)
      div.addEventListener('mouseup', (e) => {
        if (state.connecting && state.connecting.sourceId !== node.id && def.hasIn) {
          e.stopPropagation();
          addEdgeBetween(state.connecting.sourceId, state.connecting.sourcePort, node.id);
          state.connecting = null;
          renderEdges();
          if (state.selectedNodeId) renderInspector();
        }
      });

      els.nodesLayer.appendChild(div);
    });
  }

  function getPortCoords(nodeId, portName, dir) {
    const node = state.graph.nodes.find(n => n.id === nodeId);
    if (!node) return { x: 0, y: 0 };
    const el = els.nodesLayer.querySelector(`.nr-node[data-node-id="${nodeId}"]`);
    const w = el ? el.offsetWidth : 214;
    const h = el ? el.offsetHeight : 82;
    if (dir === 'in') return { x: node.x, y: node.y + h / 2 };
    if (portName === 'true') return { x: node.x + w, y: node.y + h * 0.34 };
    if (portName === 'false') return { x: node.x + w, y: node.y + h * 0.72 };
    return { x: node.x + w, y: node.y + h / 2 };
  }

  function bezierPath(x1, y1, x2, y2) {
    const dx = Math.max(55, Math.abs(x2 - x1) * 0.55);
    return `M ${x1} ${y1} C ${x1 + dx} ${y1}, ${x2 - dx} ${y2}, ${x2} ${y2}`;
  }

  function renderEdges() {
    const svgNS = 'http://www.w3.org/2000/svg';
    els.svg.innerHTML = '';

    state.graph.edges.forEach(edge => {
      const p1 = getPortCoords(edge.source, edge.sourcePort, 'out');
      const p2 = getPortCoords(edge.target, 'in', 'in');
      const d = bezierPath(p1.x, p1.y, p2.x, p2.y);

      const path = document.createElementNS(svgNS, 'path');
      path.setAttribute('d', d);
      const cls = ['nr-edge'];
      if (edge.sourcePort === 'true') cls.push('port-true');
      if (edge.sourcePort === 'false') cls.push('port-false');
      if (state.activeEdgeIds.has(edge.id)) cls.push('active-flow');
      path.setAttribute('class', cls.join(' '));

      const hit = document.createElementNS(svgNS, 'path');
      hit.setAttribute('d', d);
      hit.setAttribute('class', 'nr-edge-hit');
      hit.addEventListener('mouseenter', () => path.classList.add('hovered'));
      hit.addEventListener('mouseleave', () => path.classList.remove('hovered'));
      hit.addEventListener('click', (e) => {
        e.stopPropagation();
        state.graph.edges = state.graph.edges.filter(x => x.id !== edge.id);
        markDirty(true);
        renderEdges();
        if (state.selectedNodeId) renderInspector();
        SmartHome.toast('Связь удалена', 'Не забудьте нажать «Сохранить»', 'info');
      });

      els.svg.appendChild(path);
      els.svg.appendChild(hit);
    });

    if (state.connecting) {
      const temp = document.createElementNS(svgNS, 'path');
      temp.setAttribute('d', bezierPath(state.connecting.startX, state.connecting.startY, state.connecting.curX, state.connecting.curY));
      temp.setAttribute('class', 'nr-edge active-flow');
      els.svg.appendChild(temp);
    }
  }

  function renderInspector() {
    const node = state.graph.nodes.find(n => n.id === state.selectedNodeId);
    if (!node) {
      els.inspectorTitle.textContent = 'Свойства сценария';
      const sc = state.current || {};
      els.inspector.innerHTML = `
        <div class="mb-3">
          <label class="sh-label">Название сценария</label>
          <input id="scNameInp" class="sh-input" value="${SmartHome.esc(sc.name || '')}" />
        </div>
        <div class="mb-3">
          <label class="sh-label">Описание</label>
          <textarea id="scDescInp" class="sh-textarea" rows="3">${SmartHome.esc(sc.description || '')}</textarea>
        </div>
        <div class="mb-3">
          <label class="sh-label">Тип запуска</label>
          <select id="scTriggerInp" class="sh-select">
            <option value="Manual" ${sc.triggerType === 'Manual' ? 'selected' : ''}>Ручной запуск</option>
            <option value="Schedule" ${sc.triggerType === 'Schedule' ? 'selected' : ''}>По расписанию</option>
            <option value="SensorEvent" ${sc.triggerType === 'SensorEvent' ? 'selected' : ''}>Событие датчика</option>
            <option value="DeviceState" ${sc.triggerType === 'DeviceState' ? 'selected' : ''}>Состояние устройства</option>
          </select>
        </div>
        <div class="mb-3">
          <label class="sh-label">Время расписания (локальное ${SmartHome.esc(state.tzLabel)})</label>
          <input id="scSchedInp" type="time" class="sh-input" value="${SmartHome.esc(sc.scheduleTime || '')}" />
          <div style="font-size:11px;color:var(--text-muted);margin-top:4px;">Синхронизировано с вашим часовым поясом. Оставьте пустым для ручного запуска.</div>
        </div>
        <div style="padding:10px;border-radius:10px;background:var(--surface-2);font-size:12px;color:var(--text-muted);">
          <div>Узлов в графе: <strong style="color:var(--text)">${state.graph.nodes.length}</strong></div>
          <div>Связей: <strong style="color:var(--text)">${state.graph.edges.length}</strong></div>
          <div>Запусков: <strong style="color:var(--text)">${sc.executionCount || 0}</strong></div>
          <div style="margin-top:4px;">Статус: <strong style="color:var(--text)">${SmartHome.esc(sc.lastStatus || 'Готов')}</strong></div>
        </div>
      `;
      const syncScenarioProps = () => {
        if (!state.current) return;
        state.current.name = document.getElementById('scNameInp').value;
        state.current.description = document.getElementById('scDescInp').value;
        state.current.triggerType = document.getElementById('scTriggerInp').value;
        const schedVal = document.getElementById('scSchedInp').value || null;
        state.current.scheduleTime = schedVal;
        if (schedVal && state.current.triggerType === 'Manual') {
          state.current.triggerType = 'Schedule';
          document.getElementById('scTriggerInp').value = 'Schedule';
        }
        // Keep any trigger_schedule node in sync with scenario scheduleTime!
        if (schedVal) {
          let touched = false;
          state.graph.nodes.forEach(n => {
            if (n.type === 'trigger_schedule') { n.config.time = schedVal; touched = true; }
          });
          if (touched) renderNodes();
        }
        markDirty(true);
      };
      ['scNameInp', 'scDescInp', 'scTriggerInp', 'scSchedInp'].forEach(id => {
        const el = document.getElementById(id);
        el?.addEventListener('input', syncScenarioProps);
        el?.addEventListener('change', syncScenarioProps);
      });
      return;
    }

    const def = NODE_DEFS[node.type] || { title: node.type };
    els.inspectorTitle.textContent = `Узел: ${def.title}`;
    const c = node.config || {};

    const sensorOptions = (selectedId) => state.sensors.map(s =>
      `<option value="${s.id}" ${Number(selectedId) === s.id ? 'selected' : ''}>${SmartHome.esc(s.name)} (${s.currentValue} ${SmartHome.esc(s.unit)})</option>`
    ).join('');

    const deviceOptions = (selectedId, filterCat = null) => {
      const list = filterCat ? state.devices.filter(d => d.category === filterCat) : state.devices;
      const final = list.length > 0 ? list : state.devices;
      return final.map(d =>
        `<option value="${d.id}" ${Number(selectedId) === d.id ? 'selected' : ''}>${SmartHome.esc(d.name)} (${SmartHome.esc(d.roomName)})</option>`
      ).join('');
    };

    const opOptions = (cur) => ['>', '>=', '<', '<=', '==', '!='].map(o =>
      `<option value="${o}" ${cur === o ? 'selected' : ''}>${o}</option>`).join('');

    let fields = '';
    switch (node.type) {
      case 'trigger_schedule':
        fields = `
          <div class="mb-3">
            <label class="sh-label">Время срабатывания (${SmartHome.esc(state.tzLabel)})</label>
            <input type="time" class="sh-input" data-cfg="time" value="${SmartHome.esc(c.time || defaultSoonTime(2))}" />
            <div style="font-size:11px;color:var(--text-muted);margin-top:4px;">Время автоматически привяжется к расписанию сценария.</div>
          </div>`;
        break;
      case 'trigger_sensor':
      case 'cond_threshold':
        fields = `
          <div class="mb-3"><label class="sh-label">Датчик</label><select class="sh-select" data-cfg="sensorId" data-num="1">${sensorOptions(c.sensorId)}</select></div>
          <div class="mb-3"><label class="sh-label">Оператор сравнения</label><select class="sh-select" data-cfg="operator">${opOptions(c.operator || '>=')}</select></div>
          <div class="mb-3"><label class="sh-label">Пороговое значение</label><input type="number" step="0.1" class="sh-input" data-cfg="threshold" data-num="1" value="${c.threshold ?? 1}" /></div>`;
        break;
      case 'cond_time_range':
        fields = `
          <div class="mb-3"><label class="sh-label">Начало интервала</label><input type="time" class="sh-input" data-cfg="from" value="${SmartHome.esc(c.from || '18:00')}" /></div>
          <div class="mb-3"><label class="sh-label">Конец интервала</label><input type="time" class="sh-input" data-cfg="to" value="${SmartHome.esc(c.to || '07:00')}" /></div>`;
        break;
      case 'logic_delay':
        fields = `<div class="mb-3"><label class="sh-label">Задержка (мс, до 2000)</label><input type="number" min="0" max="2000" class="sh-input" data-cfg="delayMs" data-num="1" value="${c.delayMs ?? 300}" /></div>`;
        break;
      case 'action_light':
        fields = `
          <div class="mb-3"><label class="sh-label">Светильник</label><select class="sh-select" data-cfg="deviceId" data-num="1">${deviceOptions(c.deviceId, 'Lighting')}</select></div>
          <div class="mb-3"><label class="sh-label">Команда</label>
            <select class="sh-select" data-cfg="command">
              <option value="turn_on" ${c.command === 'turn_on' ? 'selected' : ''}>Включить</option>
              <option value="turn_off" ${c.command === 'turn_off' ? 'selected' : ''}>Выключить</option>
              <option value="set_light" ${c.command === 'set_light' ? 'selected' : ''}>Задать яркость/цвет</option>
            </select>
          </div>
          <div class="mb-3"><label class="sh-label">Яркость (0–100%)</label><input type="number" min="0" max="100" class="sh-input" data-cfg="brightness" data-num="1" value="${c.brightness ?? 80}" /></div>
          <div class="mb-3"><label class="sh-label">Цветовая температура (2700–6500 K)</label><input type="number" min="2700" max="6500" step="100" class="sh-input" data-cfg="colorTemp" data-num="1" value="${c.colorTemp ?? 4000}" /></div>
          <div class="mb-3"><label class="sh-label">RGB-цвет</label><input type="color" class="sh-input" style="height:36px;padding:3px;" data-cfg="colorHex" value="${SmartHome.esc(c.colorHex || '#FFF3D6')}" /></div>`;
        break;
      case 'action_climate':
        fields = `
          <div class="mb-3"><label class="sh-label">Климатическое устройство</label><select class="sh-select" data-cfg="deviceId" data-num="1">${deviceOptions(c.deviceId, 'Climate')}</select></div>
          <div class="mb-3"><label class="sh-label">Целевая температура (°C)</label><input type="number" min="16" max="30" step="0.5" class="sh-input" data-cfg="targetTemp" data-num="1" value="${c.targetTemp ?? 22}" /></div>
          <div class="mb-3"><label class="sh-label">Режим</label>
            <select class="sh-select" data-cfg="mode">
              <option value="Auto" ${c.mode === 'Auto' ? 'selected' : ''}>Авто</option>
              <option value="Heat" ${c.mode === 'Heat' ? 'selected' : ''}>Обогрев</option>
              <option value="Cool" ${c.mode === 'Cool' ? 'selected' : ''}>Охлаждение</option>
              <option value="Fan" ${c.mode === 'Fan' ? 'selected' : ''}>Вентиляция</option>
              <option value="Off" ${c.mode === 'Off' ? 'selected' : ''}>Выкл</option>
            </select>
          </div>`;
        break;
      case 'action_device':
        fields = `
          <div class="mb-3"><label class="sh-label">Устройство</label><select class="sh-select" data-cfg="deviceId" data-num="1">${deviceOptions(c.deviceId)}</select></div>
          <div class="mb-3"><label class="sh-label">Команда</label>
            <select class="sh-select" data-cfg="command">
              <option value="turn_on" ${c.command === 'turn_on' ? 'selected' : ''}>Включить</option>
              <option value="turn_off" ${c.command === 'turn_off' ? 'selected' : ''}>Выключить</option>
              <option value="toggle" ${c.command === 'toggle' ? 'selected' : ''}>Переключить</option>
            </select>
          </div>`;
        break;
      case 'action_lock':
        fields = `
          <div class="mb-3"><label class="sh-label">Электронный замок</label><select class="sh-select" data-cfg="deviceId" data-num="1">${deviceOptions(c.deviceId, 'Lock')}</select></div>
          <div class="mb-3"><label class="sh-label">Действие</label>
            <select class="sh-select" data-cfg="locked" data-bool="1">
              <option value="true" ${String(c.locked) !== 'false' ? 'selected' : ''}>Заблокировать</option>
              <option value="false" ${String(c.locked) === 'false' ? 'selected' : ''}>Разблокировать</option>
            </select>
          </div>`;
        break;
      case 'action_security':
        fields = `
          <div class="mb-3"><label class="sh-label">Состояние охраны</label>
            <select class="sh-select" data-cfg="armed" data-bool="1">
              <option value="true" ${String(c.armed) !== 'false' ? 'selected' : ''}>Поставить на охрану</option>
              <option value="false" ${String(c.armed) === 'false' ? 'selected' : ''}>Снять с охраны</option>
            </select>
          </div>
          <div class="mb-3"><label class="sh-label">Режим</label><input class="sh-input" data-cfg="mode" value="${SmartHome.esc(c.mode || 'Полная охрана')}" /></div>`;
        break;
      case 'action_notify':
      case 'action_log':
        fields = `
          <div class="mb-3"><label class="sh-label">Заголовок</label><input class="sh-input" data-cfg="title" value="${SmartHome.esc(c.title || '')}" /></div>
          <div class="mb-3"><label class="sh-label">Сообщение</label><textarea class="sh-textarea" rows="3" data-cfg="message">${SmartHome.esc(c.message || '')}</textarea></div>
          ${node.type === 'action_notify' ? `
          <div class="mb-3"><label class="sh-label">Уровень</label>
            <select class="sh-select" data-cfg="severity">
              <option value="Info" ${c.severity === 'Info' ? 'selected' : ''}>Информация</option>
              <option value="Warning" ${c.severity === 'Warning' ? 'selected' : ''}>Предупреждение</option>
              <option value="Critical" ${c.severity === 'Critical' ? 'selected' : ''}>Критический</option>
            </select>
          </div>` : ''}`;
        break;
      default:
        fields = `<div style="font-size:12px;color:var(--text-muted);margin-bottom:12px;">Этот узел не требует дополнительных параметров.</div>`;
    }

    const outEdges = state.graph.edges.filter(e => e.source === node.id);
    const targetCandidates = state.graph.nodes.filter(n => n.id !== node.id && (NODE_DEFS[n.type]?.hasIn !== false));
    const portLabels = { out: 'Выход', true: 'ДА', false: 'НЕТ' };

    els.inspector.innerHTML = `
      <div class="mb-3">
        <label class="sh-label">Подпись узла</label>
        <input id="nodeLabelInp" class="sh-input" value="${SmartHome.esc(node.label)}" />
      </div>
      ${fields}
      <div style="border-top:1px solid var(--border);padding-top:10px;margin-top:10px;">
        <div class="sh-label" style="margin-bottom:6px;">🔗 Связи (куда идёт сигнал)</div>
        ${outEdges.length ? outEdges.map(ed => {
          const tgt = state.graph.nodes.find(x => x.id === ed.target);
          return `<div style="display:flex;align-items:center;justify-content:space-between;gap:6px;padding:5px 8px;border-radius:8px;background:var(--surface-2);font-size:12px;margin-bottom:5px;">
            <span><strong>${portLabels[ed.sourcePort] || ed.sourcePort}</strong> → ${SmartHome.esc(tgt?.label || ed.target)}</span>
            <button type="button" class="sh-btn sh-btn-sm sh-btn-ghost" style="padding:2px 6px;color:var(--danger);" data-del-edge="${ed.id}">✕</button>
          </div>`;
        }).join('') : '<div style="font-size:11.5px;color:var(--text-muted);margin-bottom:6px;">Пока нет исходящих связей.</div>'}
        ${targetCandidates.length ? `
          <div style="display:flex;gap:5px;flex-wrap:wrap;margin-top:6px;">
            ${def.outs.length > 1 ? `<select id="nrQuickEdgePort" class="sh-select" style="width:72px;"><option value="true">ДА</option><option value="false">НЕТ</option></select>` : ''}
            <select id="nrQuickEdgeTarget" class="sh-select" style="flex:1;min-width:120px;">
              ${targetCandidates.map(t => `<option value="${t.id}">${SmartHome.esc(t.label)}</option>`).join('')}
            </select>
            <button type="button" class="sh-btn sh-btn-sm sh-btn-primary" id="nrQuickEdgeAddBtn">+ Связь</button>
          </div>` : ''}
      </div>
      <div style="border-top:1px solid var(--border);padding-top:12px;margin-top:12px;display:flex;justify-content:space-between;gap:8px;">
        <button class="sh-btn sh-btn-sm" id="nrDeselectBtn">← К сценарию</button>
        <button class="sh-btn sh-btn-danger sh-btn-sm" id="nrDeleteNodeBtn">Удалить узел</button>
      </div>
    `;

    const refreshCardTextOnly = () => {
      const cardEl = els.nodesLayer.querySelector(`.nr-node[data-node-id="${node.id}"]`);
      if (cardEl) {
        const tEl = cardEl.querySelector('.nr-node-title');
        const sEl = cardEl.querySelector('.nr-node-sub');
        if (tEl) tEl.textContent = node.label;
        if (sEl) sEl.textContent = nodeSubtitle(node);
      } else {
        renderNodes();
      }
    };

    const onLabelChange = (e) => {
      node.label = e.target.value;
      markDirty(true);
      refreshCardTextOnly();
    };
    document.getElementById('nodeLabelInp')?.addEventListener('input', onLabelChange);
    document.getElementById('nodeLabelInp')?.addEventListener('change', onLabelChange);

    els.inspector.querySelectorAll('[data-cfg]').forEach(inp => {
      const applyCfg = () => {
        const k = inp.dataset.cfg;
        let v = inp.value;
        if (inp.dataset.num) v = v === '' ? null : Number(v);
        if (inp.dataset.bool) v = (v === 'true');
        node.config[k] = v;
        if (node.type === 'trigger_schedule' && k === 'time' && v && state.current) {
          state.current.triggerType = 'Schedule';
          state.current.scheduleTime = v;
        }
        markDirty(true);
        refreshCardTextOnly();
      };
      inp.addEventListener('input', applyCfg);
      inp.addEventListener('change', applyCfg);
    });

    els.inspector.querySelectorAll('[data-del-edge]').forEach(btn => {
      btn.addEventListener('click', () => {
        state.graph.edges = state.graph.edges.filter(e => e.id !== btn.dataset.delEdge);
        markDirty(true);
        renderEdges();
        renderInspector();
      });
    });

    document.getElementById('nrQuickEdgeAddBtn')?.addEventListener('click', () => {
      const port = document.getElementById('nrQuickEdgePort')?.value || 'out';
      const targetId = document.getElementById('nrQuickEdgeTarget')?.value;
      if (addEdgeBetween(node.id, port, targetId)) {
        renderEdges();
        renderInspector();
      }
    });

    document.getElementById('nrDeselectBtn')?.addEventListener('click', () => {
      state.selectedNodeId = null;
      renderAll();
    });
    document.getElementById('nrDeleteNodeBtn')?.addEventListener('click', () => deleteNode(node.id));
  }

  function bindCanvasEvents() {
    els.canvasWrap.addEventListener('dragover', (e) => e.preventDefault());
    els.canvasWrap.addEventListener('drop', (e) => {
      e.preventDefault();
      const type = e.dataTransfer.getData('text/plain');
      if (!NODE_DEFS[type]) return;
      const rect = els.canvasWrap.getBoundingClientRect();
      const x = (e.clientX - rect.left - state.panX) / state.scale - 100;
      const y = (e.clientY - rect.top - state.panY) / state.scale - 35;
      addNode(type, x, y);
    });

    els.canvasWrap.addEventListener('mousedown', (e) => {
      if (e.target.closest('.nr-node') || e.target.closest('.nr-canvas-controls')) return;
      state.selectedNodeId = null;
      state.panning = { startX: e.clientX, startY: e.clientY, origPanX: state.panX, origPanY: state.panY };
      renderAll();
    });

    const handlePointerMove = (clientX, clientY) => {
      if (state.draggingNode) {
        const d = state.draggingNode;
        const dx = (clientX - d.startMouseX) / state.scale;
        const dy = (clientY - d.startMouseY) / state.scale;
        d.node.x = Math.max(0, Math.round((d.origX + dx) / 10) * 10);
        d.node.y = Math.max(0, Math.round((d.origY + dy) / 10) * 10);
        const el = els.nodesLayer.querySelector(`.nr-node[data-node-id="${d.node.id}"]`);
        if (el) { el.style.left = d.node.x + 'px'; el.style.top = d.node.y + 'px'; }
        renderEdges();
      } else if (state.connecting) {
        const rect = els.canvasWrap.getBoundingClientRect();
        state.connecting.curX = (clientX - rect.left - state.panX) / state.scale;
        state.connecting.curY = (clientY - rect.top - state.panY) / state.scale;
        renderEdges();
      } else if (state.panning) {
        state.panX = state.panning.origPanX + (clientX - state.panning.startX);
        state.panY = state.panning.origPanY + (clientY - state.panning.startY);
        applyTransform();
      }
    };

    const handlePointerEnd = (e) => {
      if (state.draggingNode) {
        if (state.draggingNode.origX !== state.draggingNode.node.x || state.draggingNode.origY !== state.draggingNode.node.y) {
          markDirty(true);
        }
        state.draggingNode = null;
        renderEdges();
      }
      if (state.connecting) {
        // Support touch-drop onto target node/port
        const touch = e?.changedTouches?.[0];
        if (touch) {
          const hitEl = document.elementFromPoint(touch.clientX, touch.clientY);
          const targetNodeEl = hitEl?.closest?.('.nr-node');
          const targetId = targetNodeEl?.dataset?.nodeId;
          if (targetId && targetId !== state.connecting.sourceId) {
            const targetNode = state.graph.nodes.find(n => n.id === targetId);
            if (targetNode && NODE_DEFS[targetNode.type]?.hasIn !== false) {
              addEdgeBetween(state.connecting.sourceId, state.connecting.sourcePort, targetId);
            }
          }
        }
        state.connecting = null;
        renderEdges();
        if (state.selectedNodeId) renderInspector();
      }
      state.panning = null;
    };

    els.canvasWrap.addEventListener('touchstart', (e) => {
      if (e.touches.length !== 1 || e.target.closest('.nr-node') || e.target.closest('.nr-canvas-controls')) return;
      state.selectedNodeId = null;
      state.panning = { startX: e.touches[0].clientX, startY: e.touches[0].clientY, origPanX: state.panX, origPanY: state.panY };
      renderAll();
    }, { passive: true });

    window.addEventListener('mousemove', (e) => handlePointerMove(e.clientX, e.clientY));
    window.addEventListener('touchmove', (e) => {
      if (e.touches.length === 1 && (state.draggingNode || state.panning || state.connecting)) {
        e.preventDefault();
        handlePointerMove(e.touches[0].clientX, e.touches[0].clientY);
      }
    }, { passive: false });
    window.addEventListener('mouseup', handlePointerEnd);
    window.addEventListener('touchend', handlePointerEnd);

    document.addEventListener('keydown', (e) => {
      if (e.key === 'Delete' && state.selectedNodeId && !['INPUT', 'TEXTAREA', 'SELECT'].includes(document.activeElement?.tagName)) {
        deleteNode(state.selectedNodeId);
      }
    });
  }

  function bindToolbarEvents() {
    els.scenarioSelect.addEventListener('change', async () => {
      if (!els.scenarioSelect.value) return;
      const targetId = Number(els.scenarioSelect.value);
      if (state.isDirty) {
        const ok = await SmartHome.confirm('Есть несохранённые изменения. Переключить сценарий без сохранения?', {
          title: 'Несохранённые изменения',
          confirmText: 'Переключить',
          cancelText: 'Остаться',
          warning: true
        });
        if (!ok) {
          renderScenarioDropdown(state.current?.id);
          return;
        }
      }
      const sc = state.scenarios.find(s => s.id === targetId);
      if (sc) {
        loadScenarioIntoEditor(sc);
        renderScenarioDropdown(sc.id);
      }
    });

    document.getElementById('nrNewBtn')?.addEventListener('click', () => {
      createDraftScenario(false);
      SmartHome.toast('Создан черновик', 'Настройте узлы и нажмите «Сохранить»', 'info');
    });

    document.getElementById('nrNewSchedBtn')?.addEventListener('click', () => {
      createDraftScenario(true);
      SmartHome.toast('Сценарий по времени', 'Укажите нужное время и действие устройства справа, затем нажмите «Сохранить»', 'info');
    });

    document.getElementById('nrSaveBtn')?.addEventListener('click', saveCurrentScenario);
    document.getElementById('nrRunBtn')?.addEventListener('click', runCurrentScenario);
    document.getElementById('nrDeleteScenarioBtn')?.addEventListener('click', deleteCurrentScenario);
    document.getElementById('nrZoomInBtn')?.addEventListener('click', () => { state.scale = Math.min(1.6, +(state.scale + 0.1).toFixed(2)); applyTransform(); });
    document.getElementById('nrZoomOutBtn')?.addEventListener('click', () => { state.scale = Math.max(0.55, +(state.scale - 0.1).toFixed(2)); applyTransform(); });
    document.getElementById('nrFitBtn')?.addEventListener('click', () => { fitView(); applyTransform(); });

    els.enableToggle?.addEventListener('change', async () => {
      if (!state.current) return;
      state.current.isEnabled = els.enableToggle.checked;
      if (!state.current.id) { markDirty(true); return; }
      try {
        await SmartHome.api(`/api/scenarios/${state.current.id}/toggle`, {
          method: 'POST',
          body: { isEnabled: els.enableToggle.checked }
        });
        SmartHome.toast(state.current.isEnabled ? 'Сценарий включен' : 'Сценарий остановлен', state.current.name, 'success');
        await refreshScenarioListKeepEditor(state.current.id);
      } catch (e) {
        SmartHome.toast('Ошибка', e.message, 'danger');
      }
    });
  }

  function fitView() {
    if (state.graph.nodes.length === 0) {
      state.scale = 1; state.panX = 20; state.panY = 20; return;
    }
    const maxX = Math.max(...state.graph.nodes.map(n => n.x + 230));
    const wrapW = els.canvasWrap?.clientWidth || 720;
    state.scale = maxX > wrapW - 40 ? Math.max(0.65, +((wrapW - 40) / maxX).toFixed(2)) : 1;
    state.panX = 20;
    state.panY = 20;
  }

  async function saveCurrentScenario() {
    if (!state.current) return null;

    // Ensure scheduleTime & triggerType reflect trigger_schedule node before sending
    const schedNode = state.graph.nodes.find(n => n.type === 'trigger_schedule');
    if (schedNode && schedNode.config?.time) {
      state.current.triggerType = 'Schedule';
      state.current.scheduleTime = schedNode.config.time;
    }

    const payload = {
      id: state.current.id || null,
      name: (state.current.name || '').trim() || 'Без названия',
      description: state.current.description || '',
      triggerType: state.current.triggerType || 'Manual',
      scheduleTime: state.current.scheduleTime || null,
      isEnabled: els.enableToggle ? els.enableToggle.checked : true,
      flowGraphJson: JSON.stringify(state.graph)
    };
    try {
      const saved = await SmartHome.api('/api/scenarios', { method: 'POST', body: payload });
      state.current.id = saved.id;
      state.current.name = saved.name;
      state.current.description = saved.description;
      state.current.triggerType = saved.triggerType;
      state.current.scheduleTime = saved.scheduleTime;
      state.current.isEnabled = saved.isEnabled;
      state.current.lastStatus = saved.lastStatus;
      markDirty(false);
      await refreshScenarioListKeepEditor(saved.id);
      renderInspector();
      const schedInfo = saved.scheduleTime ? ` • ⏰ ${saved.scheduleTime} (${state.tzLabel})` : '';
      SmartHome.toast('Сценарий сохранён', `«${saved.name}»${schedInfo}`, 'success');
      return saved;
    } catch (e) {
      SmartHome.toast('Ошибка сохранения', e.message, 'danger');
      return null;
    }
  }

  async function runCurrentScenario() {
    // Save unsaved changes first so the engine executes the exact graph on screen
    let targetId = state.current?.id;
    if (!targetId || state.isDirty) {
      const saved = await saveCurrentScenario();
      if (!saved) return;
      targetId = saved.id;
    }
    try {
      const res = await SmartHome.api(`/api/scenarios/${targetId}/run`, { method: 'POST' });
      animateTrace(res);
      await loadCatalogs();
      await refreshScenarioListKeepEditor(targetId);
    } catch (e) {
      SmartHome.toast('Ошибка выполнения потока', e.message, 'danger');
    }
  }

  async function deleteCurrentScenario() {
    if (!state.current?.id) return;
    const ok = await SmartHome.confirm(`Удалить сценарий «${state.current.name}»?`, {
      title: 'Удаление сценария',
      confirmText: 'Удалить',
      danger: true
    });
    if (!ok) return;
    try {
      await SmartHome.api(`/api/scenarios/${state.current.id}`, { method: 'DELETE' });
      SmartHome.toast('Сценарий удален', state.current.name, 'warning');
      state.current = null;
      await loadScenarios();
    } catch (e) {
      SmartHome.toast('Ошибка удаления', e.message, 'danger');
    }
  }

  function animateTrace(trace) {
    const key = `${trace.scenarioId}|${trace.executedAt}`;
    if (state.lastTraceKey === key) return;
    state.lastTraceKey = key;

    (state.traceTimers || []).forEach(t => clearTimeout(t));
    state.traceTimers = [];
    state.traceByNode = {};
    state.activeEdgeIds = new Set();
    renderNodes();
    renderEdges();

    if (els.traceSummary) {
      els.traceSummary.innerHTML = `<span class="sh-pill ${trace.success ? 'sh-pill-success' : 'sh-pill-warning'}">${SmartHome.esc(trace.summary)}</span> <span style="font-size:12px;color:var(--text-muted);margin-left:8px;">${SmartHome.fmtTime(trace.executedAt)}</span>`;
    }
    if (els.traceList) els.traceList.innerHTML = '';

    (trace.steps || []).forEach((step, idx) => {
      const timer = setTimeout(() => {
        state.traceByNode[step.nodeId] = step;
        (step.activatedEdgeIds || []).forEach(eid => state.activeEdgeIds.add(eid));
        renderNodes();
        renderEdges();

        if (els.traceList) {
          const badgeCls = step.status === 'error' ? 'sh-pill-danger' : (step.status === 'false' ? 'sh-pill-warning' : 'sh-pill-success');
          const row = document.createElement('div');
          row.className = 'nr-trace-row';
          row.innerHTML = `
            <span style="color:var(--text-muted);width:24px;">#${idx + 1}</span>
            <span class="sh-pill ${badgeCls}" style="padding:1px 8px;font-size:10.5px;min-width:58px;justify-content:center;">${SmartHome.esc(step.status.toUpperCase())}</span>
            <strong style="min-width:170px;">${SmartHome.esc(step.label)}</strong>
            <span style="color:var(--text-muted);flex:1;">${SmartHome.esc(step.message)}</span>
            <span style="color:var(--text-muted);font-size:11px;">${step.durationMs} мс</span>
          `;
          els.traceList.appendChild(row);
          els.traceList.scrollTop = els.traceList.scrollHeight;
        }
      }, idx * 180);
      state.traceTimers.push(timer);
    });
  }

  return { init };
})();
