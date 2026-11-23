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
    traceTimers: []
  };

  const els = {};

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

    renderPalette();
    bindCanvasEvents();
    bindToolbarEvents();

    // Listen for live traces triggered via IoT simulator or background scheduler!
    SmartHome.on('scenarioTrace', (trace) => {
      if (state.current && trace.scenarioId === state.current.id) {
        animateTrace(trace);
      }
      loadScenarios(state.current?.id);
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

  async function loadScenarios(selectId = null) {
    state.scenarios = await SmartHome.api('/api/scenarios');
    if (!state.scenarios.length) {
      els.scenarioSelect.innerHTML = '<option value="">Нет сохраненных сценариев — создайте новый</option>';
      state.current = {
        id: null,
        name: 'Новый сценарий',
        description: 'Соберите поток из узлов слева и нажмите «Сохранить»',
        triggerType: 'Manual',
        scheduleTime: null,
        isEnabled: true,
        executionCount: 0,
        lastStatus: 'Черновик'
      };
      state.graph = {
        nodes: [
          { id: 'n1', type: 'trigger_manual', label: 'Ручной запуск', x: 80, y: 140, config: {} },
          { id: 'n2', type: 'action_notify', label: 'Уведомление', x: 380, y: 140, config: { title: 'Сценарий выполнен', message: 'Поток успешно отработал.', severity: 'Info' } }
        ],
        edges: [{ id: 'e1', source: 'n1', sourcePort: 'out', target: 'n2' }]
      };
      fitView();
      renderAll();
      return;
    }

    els.scenarioSelect.innerHTML = state.scenarios.map(s =>
      `<option value="${s.id}">${s.isEnabled ? '●' : '○'} ${SmartHome.esc(s.name)} (${s.executionCount} зап.)</option>`
    ).join('');

    const targetId = selectId || state.current?.id || state.scenarios[0]?.id;
    const found = state.scenarios.find(s => s.id === Number(targetId)) || state.scenarios[0];
    if (found) {
      els.scenarioSelect.value = found.id;
      loadScenarioIntoEditor(found);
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
      x: Math.round(x / 20) * 20,
      y: Math.round(y / 20) * 20,
      config: cfg
    };
    state.graph.nodes.push(node);
    state.selectedNodeId = node.id;
    renderAll();
  }

  function deleteNode(nodeId) {
    state.graph.nodes = state.graph.nodes.filter(n => n.id !== nodeId);
    state.graph.edges = state.graph.edges.filter(e => e.source !== nodeId && e.target !== nodeId);
    if (state.selectedNodeId === nodeId) state.selectedNodeId = null;
    renderAll();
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

      // Start wire connection from output port
      div.querySelectorAll('.nr-port[data-port-dir="out"]').forEach(port => {
        port.addEventListener('mousedown', (e) => {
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
        });
      });

      // Finish wire connection on input port
      div.querySelectorAll('.nr-port[data-port-dir="in"]').forEach(port => {
        port.addEventListener('mouseup', (e) => {
          e.stopPropagation();
          if (state.connecting && state.connecting.sourceId !== node.id) {
            const exists = state.graph.edges.some(ed =>
              ed.source === state.connecting.sourceId &&
              ed.sourcePort === state.connecting.sourcePort &&
              ed.target === node.id);
            if (!exists) {
              state.graph.edges.push({
                id: 'e' + Date.now().toString(36).slice(-4) + Math.random().toString(36).slice(2, 4),
                source: state.connecting.sourceId,
                sourcePort: state.connecting.sourcePort,
                target: node.id
              });
            }
          }
          state.connecting = null;
          renderEdges();
        });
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
        renderEdges();
        SmartHome.toast('Связь удалена', 'Клик по проводу удаляет соединение', 'info');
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
          <label class="sh-label">Время расписания (HH:mm)</label>
          <input id="scSchedInp" class="sh-input" placeholder="07:00" value="${SmartHome.esc(sc.scheduleTime || '')}" />
        </div>
        <div style="padding:10px;border-radius:10px;background:var(--surface-2);font-size:12px;color:var(--text-muted);">
          <div>Узлов в графе: <strong style="color:var(--text)">${state.graph.nodes.length}</strong></div>
          <div>Связей: <strong style="color:var(--text)">${state.graph.edges.length}</strong></div>
          <div>Запусков: <strong style="color:var(--text)">${sc.executionCount || 0}</strong></div>
          <div style="margin-top:4px;">Статус: <strong style="color:var(--text)">${SmartHome.esc(sc.lastStatus || 'Готов')}</strong></div>
        </div>
      `;
      ['scNameInp', 'scDescInp', 'scTriggerInp', 'scSchedInp'].forEach(id => {
        document.getElementById(id)?.addEventListener('input', () => {
          if (!state.current) return;
          state.current.name = document.getElementById('scNameInp').value;
          state.current.description = document.getElementById('scDescInp').value;
          state.current.triggerType = document.getElementById('scTriggerInp').value;
          state.current.scheduleTime = document.getElementById('scSchedInp').value || null;
        });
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
        fields = `<div class="mb-3"><label class="sh-label">Время срабатывания (HH:mm)</label><input class="sh-input" data-cfg="time" value="${SmartHome.esc(c.time || '07:00')}" /></div>`;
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
          <div class="mb-3"><label class="sh-label">Начало интервала (HH:mm)</label><input class="sh-input" data-cfg="from" value="${SmartHome.esc(c.from || '18:00')}" /></div>
          <div class="mb-3"><label class="sh-label">Конец интервала (HH:mm)</label><input class="sh-input" data-cfg="to" value="${SmartHome.esc(c.to || '07:00')}" /></div>`;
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

    els.inspector.innerHTML = `
      <div class="mb-3">
        <label class="sh-label">Подпись узла</label>
        <input id="nodeLabelInp" class="sh-input" value="${SmartHome.esc(node.label)}" />
      </div>
      ${fields}
      <div style="border-top:1px solid var(--border);padding-top:12px;margin-top:12px;display:flex;justify-content:space-between;gap:8px;">
        <button class="sh-btn sh-btn-sm" id="nrDeselectBtn">К сценарию</button>
        <button class="sh-btn sh-btn-danger sh-btn-sm" id="nrDeleteNodeBtn">Удалить узел</button>
      </div>
    `;

    document.getElementById('nodeLabelInp')?.addEventListener('input', (e) => {
      node.label = e.target.value;
      renderNodes();
    });
    els.inspector.querySelectorAll('[data-cfg]').forEach(inp => {
      inp.addEventListener('input', () => {
        const k = inp.dataset.cfg;
        let v = inp.value;
        if (inp.dataset.num) v = v === '' ? null : Number(v);
        if (inp.dataset.bool) v = (v === 'true');
        node.config[k] = v;
        renderNodes();
      });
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

    const handlePointerEnd = () => {
      if (state.draggingNode) { state.draggingNode = null; renderEdges(); }
      if (state.connecting) { state.connecting = null; renderEdges(); }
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
    els.scenarioSelect.addEventListener('change', () => {
      const sc = state.scenarios.find(s => s.id === Number(els.scenarioSelect.value));
      if (sc) loadScenarioIntoEditor(sc);
    });

    document.getElementById('nrNewBtn')?.addEventListener('click', () => {
      state.current = {
        id: null,
        name: 'Новый сценарий',
        description: 'Пользовательский визуальный сценарий автоматизации',
        triggerType: 'Manual',
        scheduleTime: null,
        isEnabled: true,
        executionCount: 0,
        lastStatus: 'Черновик'
      };
      state.graph = {
        nodes: [
          { id: 'n1', type: 'trigger_manual', label: 'Ручной запуск', x: 80, y: 140, config: {} },
          { id: 'n2', type: 'action_notify', label: 'Уведомление', x: 380, y: 140, config: { title: 'Новый сценарий', message: 'Поток успешно выполнен!', severity: 'Info' } }
        ],
        edges: [{ id: 'e1', source: 'n1', sourcePort: 'out', target: 'n2' }]
      };
      state.selectedNodeId = null;
      state.traceByNode = {};
      state.activeEdgeIds = new Set();
      if (els.enableToggle) els.enableToggle.checked = true;
      fitView();
      renderAll();
      SmartHome.toast('Создан черновик', 'Добавьте узлы, соедините порты и нажмите «Сохранить»', 'info');
    });

    document.getElementById('nrSaveBtn')?.addEventListener('click', saveCurrentScenario);
    document.getElementById('nrRunBtn')?.addEventListener('click', runCurrentScenario);
    document.getElementById('nrDeleteScenarioBtn')?.addEventListener('click', deleteCurrentScenario);
    document.getElementById('nrZoomInBtn')?.addEventListener('click', () => { state.scale = Math.min(1.6, +(state.scale + 0.1).toFixed(2)); applyTransform(); });
    document.getElementById('nrZoomOutBtn')?.addEventListener('click', () => { state.scale = Math.max(0.55, +(state.scale - 0.1).toFixed(2)); applyTransform(); });
    document.getElementById('nrFitBtn')?.addEventListener('click', () => { fitView(); applyTransform(); });

    els.enableToggle?.addEventListener('change', async () => {
      if (!state.current?.id) return;
      try {
        await SmartHome.api(`/api/scenarios/${state.current.id}/toggle`, {
          method: 'POST',
          body: { isEnabled: els.enableToggle.checked }
        });
        state.current.isEnabled = els.enableToggle.checked;
        SmartHome.toast(state.current.isEnabled ? 'Сценарий включен' : 'Сценарий остановлен', state.current.name, 'success');
        await loadScenarios(state.current.id);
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
    const payload = {
      id: state.current.id || null,
      name: state.current.name || 'Без названия',
      description: state.current.description || '',
      triggerType: state.current.triggerType || 'Manual',
      scheduleTime: state.current.scheduleTime || null,
      isEnabled: els.enableToggle ? els.enableToggle.checked : true,
      flowGraphJson: JSON.stringify(state.graph)
    };
    try {
      const saved = await SmartHome.api('/api/scenarios', { method: 'POST', body: payload });
      SmartHome.toast('Сценарий сохранен в PostgreSQL', `«${saved.name}» (${state.graph.nodes.length} узл., ${state.graph.edges.length} связ.)`, 'success');
      await loadScenarios(saved.id);
      return saved;
    } catch (e) {
      SmartHome.toast('Ошибка сохранения', e.message, 'danger');
      return null;
    }
  }

  async function runCurrentScenario() {
    // Save unsaved changes first so the engine executes the exact graph on screen
    const saved = await saveCurrentScenario();
    if (!saved) return;
    try {
      const res = await SmartHome.api(`/api/scenarios/${saved.id}/run`, { method: 'POST' });
      animateTrace(res);
      await loadCatalogs();
      await loadScenarios(saved.id);
    } catch (e) {
      SmartHome.toast('Ошибка выполнения потока', e.message, 'danger');
    }
  }

  async function deleteCurrentScenario() {
    if (!state.current?.id) return;
    if (!confirm(`Удалить сценарий «${state.current.name}»?`)) return;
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
