// Utilitários chamados pelo Blazor via JS interop.
window.app = window.app || {};

app.apresentacao = (on) => {
    document.body.classList.toggle('apresentacao', !!on);
    try { localStorage.setItem('ct-apres', on ? '1' : '0'); } catch { }
    setTimeout(() => { for (const id in app.mapa._m) app.mapa._m[id].map.invalidateSize(); }, 250);
};

// Modo automático (apresentação em tela cheia): Esc interrompe.
app.autoTela = (on, ref) => {
    document.body.classList.toggle('auto-on', !!on);
    if (app._autoKey) { document.removeEventListener('keydown', app._autoKey); app._autoKey = null; }
    if (on && ref) {
        app._autoKey = e => { if (e.key === 'Escape') ref.invokeMethodAsync('PararAutoJs'); };
        document.addEventListener('keydown', app._autoKey);
    }
    setTimeout(() => { for (const id in app.mapa._m) app.mapa._m[id].map.invalidateSize(); }, 250);
};

// rola lentamente de cima para baixo durante `ms` (apresentação automática da agenda).
// Com `id`, rola só aquela caixa (a agenda): o cabeçalho com os técnicos fica congelado no topo dela.
app._rolavel = (id) => {
    const c = id && document.getElementById(id);
    return c && c.scrollHeight - c.clientHeight > 8 ? c : (document.scrollingElement || document.documentElement);
};
app.autoAltura = (id) => { const el = app._rolavel(id); return Math.max(0, el.scrollHeight - el.clientHeight); };
app.alturaTela = () => window.innerHeight;
app.autoRolar = (ms, id) => {
    const el = app._rolavel(id);
    el.scrollTop = 0;
    const max = el.scrollHeight - el.clientHeight;
    if (max <= 8) return;
    // começa e termina parado por ~12% do tempo; no meio, velocidade constante
    const t0 = performance.now(), ini = ms * 0.12, dur = ms * 0.76;
    const passo = (t) => {
        if (!document.body.classList.contains('auto-on')) return;
        const f = Math.min(1, Math.max(0, (t - t0 - ini) / dur));
        el.scrollTop = max * f;
        if (t - t0 < ms) requestAnimationFrame(passo);
    };
    requestAnimationFrame(passo);
};

app.apresentacaoAtual = () => document.body.classList.contains('apresentacao');

app.baixarTexto = (nome, mime, texto, bom) => {
    const blob = new Blob([bom ? '﻿' : '', texto], { type: mime });
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob); a.download = nome;
    document.body.appendChild(a); a.click(); a.remove();
    setTimeout(() => URL.revokeObjectURL(a.href), 2000);
};

app.imprimir = () => window.print();

// ---------------------------------------------------------------- mapa (Leaflet)
app.mapa = {
    _m: {},

    iniciar(id, ref, cfg) {
        const el = document.getElementById(id);
        if (!el || typeof L === 'undefined') return false;
        this.destruir(id);
        const map = L.map(el, { zoomControl: true, worldCopyJump: true }).setView(cfg.centro || [-15, -52], cfg.zoom || 4);
        if (cfg.tileUrl) {
            let erros = 0;
            const tl = L.tileLayer(cfg.tileUrl, { maxZoom: 18, attribution: cfg.atribuicao || '', referrerPolicy: 'strict-origin-when-cross-origin' }).addTo(map);
            tl.on('tileerror', () => {
                if (++erros === 6 && !el.querySelector('.mapa-aviso')) {
                    const d = document.createElement('div'); d.className = 'mapa-aviso';
                    d.textContent = (/(^|; )ct-idioma=es/.test(document.cookie) ? 'No fue posible cargar el fondo del mapa (bloqueo de red o del proveedor). Los marcadores y rutas siguen siendo válidos. Vea Mapa:TileUrl en la configuración.' : 'Não foi possível carregar o fundo do mapa (bloqueio de rede ou do provedor). Marcadores e rotas continuam válidos. Veja Mapa:TileUrl na configuração.');
                    el.appendChild(d);
                }
            });
        }
        const camada = L.layerGroup().addTo(map);
        this._m[id] = { map, camada, ref, ro: null };
        // o contêiner muda de tamanho (painel lateral, modo apresentação): reajusta
        if (window.ResizeObserver) {
            const ro = new ResizeObserver(() => map.invalidateSize());
            ro.observe(el); this._m[id].ro = ro;
        }
        setTimeout(() => map.invalidateSize(), 50);
        return true;
    },

    destruir(id) {
        const o = this._m[id];
        if (!o) return;
        try { if (o.ro) o.ro.disconnect(); o.map.stop(); o.map.off(); o.map.remove(); } catch { }
        delete this._m[id];
    },

    // dados: { grupos:[{chave,lat,lon,titulo,cor,tracejado,rotulo,tecnicos:[{nome,cor}]}], rotas:[{de,para,cor,titulo}], ajustar:bool }
    desenhar(id, dados) {
        const o = this._m[id];
        if (!o) return;
        o.camada.clearLayers();
        const pts = [];
        for (const r of dados.rotas || []) {
            const l = L.polyline([r.de, r.para], { color: r.cor, weight: 3, dashArray: '8 8', opacity: .85 }).addTo(o.camada);
            l.bindTooltip(r.titulo, { sticky: true });
            L.circleMarker(r.de, { radius: 5, color: r.cor, fillColor: '#fff', fillOpacity: 1, weight: 2 }).addTo(o.camada);
            pts.push(r.de, r.para);
        }
        for (const g of dados.grupos || []) {
            const n = g.tecnicos.length;
            const html = `<div class="mk ${g.tracejado ? 'mk-prev' : 'mk-conf'} ${g.viagem ? 'mk-viagem' : ''} ${g.novo ? 'mk-novo' : ''} ${g.aprox ? 'mk-aprox' : ''}" style="--c:${g.cor}">` +
                `<span class="mk-n">${n > 1 ? n : g.iniciais}</span>${g.aprox ? '<span class="mk-q">≈</span>' : ''}</div>`;
            const icon = L.divIcon({ html, className: 'mk-wrap', iconSize: [38, 38], iconAnchor: [19, 19] });
            const m = L.marker([g.lat, g.lon], { icon, title: g.titulo, keyboard: true, riseOnHover: true }).addTo(o.camada);
            const nomes = g.tecnicos.map(t => `<div class="mk-tip-l"><span class="mk-dot" style="background:${t.cor}"></span>${t.nome}</div>`).join('');
            m.bindTooltip(`<div class="mk-tip"><strong>${g.titulo}</strong><div class="mk-tip-s">${g.rotulo}</div>${g.aviso ? `<div class="mk-tip-aviso">${g.aviso}</div>` : ''}${nomes}</div>`, { direction: 'top', offset: [0, -16] });
            m.on('click', () => o.ref && o.ref.invokeMethodAsync('AoClicarGrupo', g.chave));
            pts.push([g.lat, g.lon]);
        }
        for (const x of dados.extras || []) pts.push(x);
        if (dados.ajustar && pts.length) {
            if (pts.length === 1) o.map.setView(pts[0], 9);
            else o.map.fitBounds(L.latLngBounds(pts).pad(0.25), { maxZoom: 11, paddingTopLeft: document.body.classList.contains('auto-on') ? [Math.min(460, window.innerWidth * 0.44), 40] : [0, 0], paddingBottomRight: document.body.classList.contains('auto-on') ? [20, 70] : [0, 0] });
        }
    },

    foco(id, lat, lon, zoom) { const o = this._m[id]; if (o) o.map.setView([lat, lon], zoom || 10); },

    // seletor de posição (cadastro de planta): clique ou arraste o marcador
    escolher(id, ref, lat, lon, cfg) {
        if (!this.iniciar(id, ref, { centro: lat != null ? [lat, lon] : (cfg.centro || [-15, -52]), zoom: lat != null ? 14 : 4, tileUrl: cfg.tileUrl, atribuicao: cfg.atribuicao })) return false;
        const o = this._m[id];
        let mk = null;
        const colocar = (la, lo, avisar) => {
            if (mk) mk.setLatLng([la, lo]);
            else {
                mk = L.marker([la, lo], { draggable: true }).addTo(o.map);
                mk.on('dragend', () => { const p = mk.getLatLng(); ref.invokeMethodAsync('AoMover', p.lat, p.lng); });
            }
            if (avisar) ref.invokeMethodAsync('AoMover', la, lo);
        };
        if (lat != null) colocar(lat, lon, false);
        o.map.on('click', e => colocar(e.latlng.lat, e.latlng.lng, true));
        o.pos = (la, lo) => { colocar(la, lo, false); o.map.setView([la, lo], 14); };
        return true;
    },
    definir(id, lat, lon) { const o = this._m[id]; if (o && o.pos) o.pos(lat, lon); },
};

// ------------------------------------------------- arrastar e soltar (agenda)
app.dnd = {
    // Elementos [data-dnd] podem ser arrastados para células [data-drop]. Ao soltar chama
    // ref.AoSoltar(origem, destino, diasPegos) — o servidor valida ANTES de salvar.
    iniciar(raiz, ref) {
        const el = document.getElementById(raiz);
        if (!el || el._dnd) return;
        el._dnd = true;
        el.addEventListener('dragstart', e => {
            const d = e.target.closest('[data-dnd]');
            if (!d) return;
            e.dataTransfer.setData('text/plain', d.dataset.dnd);
            e.dataTransfer.effectAllowed = 'move';
            const cel = el.querySelector('[data-drop]');
            const w = cel ? cel.getBoundingClientRect().width : 0;
            el._grab = (w > 0 && d.dataset.dndgrab !== 'off') ? Math.max(0, Math.floor(e.offsetX / w)) : 0;
            setTimeout(() => { d.classList.add('arrastando'); el.classList.add('dnd-on'); }, 0);
        });
        el.addEventListener('dragend', () => {
            el.classList.remove('dnd-on');
            el.querySelectorAll('.arrastando,.drop-ativo').forEach(x => x.classList.remove('arrastando', 'drop-ativo'));
        });
        el.addEventListener('dragover', e => {
            const t = e.target.closest('[data-drop]');
            if (!t) return;
            e.preventDefault();
            e.dataTransfer.dropEffect = 'move';
            el.querySelectorAll('.drop-ativo').forEach(x => x !== t && x.classList.remove('drop-ativo'));
            t.classList.add('drop-ativo');
        });
        el.addEventListener('drop', e => {
            const t = e.target.closest('[data-drop]');
            if (!t) return;
            e.preventDefault();
            const origem = e.dataTransfer.getData('text/plain');
            el.classList.remove('dnd-on');
            ref.invokeMethodAsync('AoSoltar', origem, t.dataset.drop, el._grab || 0);
        });
    },
    parar(raiz) { const el = document.getElementById(raiz); if (el) el._dnd = false; }
};

// restaura o modo apresentação (preferência da pessoa neste navegador)
try { if (localStorage.getItem('ct-apres') === '1') document.body.classList.add('apresentacao'); } catch { }

// atalho "/" foca a busca de plantas (quando a página tem o campo)
document.addEventListener('keydown', e => {
    if (e.key !== '/' || e.ctrlKey || e.metaKey || e.altKey) return;
    const t = document.activeElement; if (t && /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName)) return;
    const b = document.getElementById('busca-plantas'); if (b) { e.preventDefault(); b.focus(); b.select(); }
});

// baixa um arquivo gerado no servidor (link de uso único)
app.baixarUrl = (url) => { const a = document.createElement('a'); a.href = url; document.body.appendChild(a); a.click(); a.remove(); };

// ------------------------------------------------- cronograma do Planner (arrastar / redimensionar barras)
// Barras .pg-bar[data-id]: arrastar move; as alças .pg-h[data-h=ini|fim] mudam o início/fim.
// Ao soltar chama ref.AoMoverBarra(id, modo, dias) — o servidor valida e grava; clique simples chama AoClicarBarra(id).
app.gantt = {
    iniciar(raiz, ref, px) {
        const el = document.getElementById(raiz);
        if (!el) return;
        el._px = px; el._ref = ref;
        if (el._gantt) return;
        el._gantt = true;
        const limpar = st => { st.bar.style.transform = ''; st.bar.style.width = ''; st.bar.classList.remove('arrastando'); if (st.tip) st.tip.remove(); };
        el.addEventListener('pointerdown', e => {
            if (e.button !== 0) return;
            const bar = e.target.closest('.pg-bar[data-id]');
            if (!bar) return;
            const h = e.target.closest('.pg-h');
            el._st = { bar, modo: h ? h.dataset.h : 'mover', x0: e.clientX, dias: 0, moveu: false, w: bar.offsetWidth, edit: bar.dataset.edit === '1' };
            try { bar.setPointerCapture(e.pointerId); } catch { }
            e.preventDefault();
        });
        el.addEventListener('pointermove', e => {
            const st = el._st; if (!st) return;
            const dx = e.clientX - st.x0;
            if (Math.abs(dx) > 4) st.moveu = true;
            if (!st.edit || !st.moveu) return;
            const px = el._px; let d = Math.round(dx / px);
            if (st.modo === 'mover') st.bar.style.transform = `translateX(${d * px}px)`;
            else if (st.modo === 'fim') { d = Math.max(d, 1 - Math.round(st.w / px)); st.bar.style.width = (st.w + d * px) + 'px'; }
            else { d = Math.min(d, Math.round(st.w / px) - 1); st.bar.style.transform = `translateX(${d * px}px)`; st.bar.style.width = (st.w - d * px) + 'px'; }
            st.dias = d;
            st.bar.classList.add('arrastando');
            if (!st.tip) { st.tip = document.createElement('span'); st.tip.className = 'pg-tip'; st.bar.appendChild(st.tip); }
            st.tip.textContent = (d > 0 ? '+' : '') + d + ' dia(s)';
        });
        el.addEventListener('pointerup', e => {
            const st = el._st; if (!st) return;
            el._st = null;
            if (!st.moveu) { limpar(st); ref = el._ref; ref.invokeMethodAsync('AoClicarBarra', st.bar.dataset.id); return; }
            if (st.edit && st.dias !== 0) el._ref.invokeMethodAsync('AoMoverBarra', st.bar.dataset.id, st.modo, st.dias).finally(() => limpar(st));
            else limpar(st);
        });
        el.addEventListener('pointercancel', () => { if (el._st) { limpar(el._st); el._st = null; } });
    }
};
