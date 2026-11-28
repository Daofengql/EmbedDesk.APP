"use strict";
(() => {
  const $ = id => document.getElementById(id), svg = $("map"), viewport = $("viewport");
  const ns = "http://www.w3.org/2000/svg";
  let hops = [], scale = 1, tx = 0, ty = 0, drag = null, fitted = false;
  const project = (lon, lat) => [(lon + 180) / 360 * 1000, (90 - lat) / 180 * 500];
  function element(tag, attrs, parent) {
    const node = document.createElementNS(ns, tag);
    for (const [key, value] of Object.entries(attrs)) node.setAttribute(key, String(value));
    parent.appendChild(node);
    return node;
  }
  function transform() {
    viewport.setAttribute("transform", `translate(${tx} ${ty}) scale(${scale})`);
    for (const pin of $("markers").children) pin.setAttribute("transform", `translate(${pin.dataset.x} ${pin.dataset.y}) scale(${1 / scale})`);
  }
  function screenPoint(event) {
    const p = svg.createSVGPoint(); p.x = event.clientX; p.y = event.clientY;
    return p.matrixTransform(svg.getScreenCTM().inverse());
  }
  function zoom(factor, x = 500, y = 250) {
    const next = Math.max(1, Math.min(24, scale * factor));
    tx = x - (x - tx) * next / scale; ty = y - (y - ty) * next / scale; scale = next;
    transform();
  }
  function located() { return hops.filter(h => Number.isFinite(h.latitude) && Number.isFinite(h.longitude)); }
  function fit() {
    const points = located().map(h => project(h.longitude, h.latitude));
    if (!points.length) { scale = 1; tx = ty = 0; transform(); return; }
    const xs = points.map(p => p[0]), ys = points.map(p => p[1]);
    const minX = Math.min(...xs), maxX = Math.max(...xs), minY = Math.min(...ys), maxY = Math.max(...ys);
    scale = Math.min(12, 800 / Math.max(60, maxX - minX), 330 / Math.max(35, maxY - minY));
    scale = Math.max(1, scale); tx = 500 - (minX + maxX) / 2 * scale; ty = 255 - (minY + maxY) / 2 * scale;
    transform();
  }
  function line(a, b, gap) {
    const p = project(a.longitude, a.latitude), q = project(b.longitude, b.latitude);
    let d;
    if (Math.abs(p[0] - q[0]) <= 500) d = `M${p}L${q}`;
    else {
      const adjusted = q[0] + (q[0] > p[0] ? -1000 : 1000), edge = adjusted < 0 ? 0 : 1000;
      const y = p[1] + (q[1] - p[1]) * (edge - p[0]) / (adjusted - p[0]);
      d = `M${p}L${edge},${y}M${1000 - edge},${y}L${q}`;
    }
    element("path", { d, class: gap ? "gap" : "" }, $("lines"));
  }
  function detailText(h) {
    const ownership = [h.asn, h.asName].filter(Boolean).join(" · ");
    const accuracy = Number.isFinite(h.accuracyKm) ? ` · 估算半径 ${h.accuracyKm} km` : "";
    return `第 ${h.hop} 跳  ${h.address}\n${[ownership, h.location, h.latency + " · " + h.status].filter(Boolean).join("\n")}${accuracy}`;
  }
  function render() {
    $("lines").replaceChildren(); $("markers").replaceChildren(); $("details").hidden = true;
    const points = located();
    for (let i = 1; i < points.length; i++) line(points[i - 1], points[i], points[i].hop !== points[i - 1].hop + 1);
    const groups = new Map();
    for (const h of points) {
      const key = `${h.latitude.toFixed(4)},${h.longitude.toFixed(4)}`;
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key).push(h);
    }
    for (const group of groups.values()) {
      const [x, y] = project(group[0].longitude, group[0].latitude), label = group.map(h => h.hop).join(",");
      const pin = element("g", { class: "pin", "data-x": x, "data-y": y, tabindex: 0, role: "button", "aria-label": `第 ${label} 跳` }, $("markers"));
      const radius = Math.min(35, Math.max(12, label.length * 3.3));
      element("circle", { r: radius }, pin);
      element("text", {}, pin).textContent = label.length > 10 ? `${group[0].hop}…` : label;
      const detail = group.map(detailText).join("\n\n");
      element("title", {}, pin).textContent = detail;
      const show = () => { $("details").textContent = detail; $("details").hidden = false; };
      pin.addEventListener("click", show);
      pin.addEventListener("keydown", e => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); show(); } });
    }
    $("counts").textContent = `已定位 ${points.length} / ${hops.length} 跳 · 虚线表示中间缺少位置`;
    $("notice").textContent = points.length ? "拖动平移 · 滚轮缩放 · 点击节点看 AS 与位置" : "暂无可定位节点；内网、超时与无坐标跳点保留在列表及拓扑中。";
    if (!fitted && points.length) { fitted = true; fit(); } else transform();
  }
  $("plus").onclick = () => zoom(1.4); $("minus").onclick = () => zoom(1 / 1.4);
  $("fit").onclick = fit; $("world").onclick = () => { scale = 1; tx = ty = 0; transform(); };
  svg.addEventListener("wheel", e => { e.preventDefault(); const p = screenPoint(e); zoom(e.deltaY < 0 ? 1.2 : 1 / 1.2, p.x, p.y); }, { passive: false });
  svg.addEventListener("pointerdown", e => { if (e.target.closest(".pin")) return; const p = screenPoint(e); drag = { x: p.x, y: p.y, tx, ty }; svg.setPointerCapture(e.pointerId); svg.classList.add("dragging"); });
  svg.addEventListener("pointermove", e => { if (!drag) return; const p = screenPoint(e); tx = drag.tx + p.x - drag.x; ty = drag.ty + p.y - drag.y; transform(); });
  const endDrag = () => { drag = null; svg.classList.remove("dragging"); };
  svg.addEventListener("pointerup", endDrag); svg.addEventListener("pointercancel", endDrag);
  window.chrome.webview.addEventListener("message", e => {
    if (!e.data || !Array.isArray(e.data.hops)) return;
    if (e.data.reset) fitted = false;
    hops = e.data.hops.slice(0, 255); render();
  });
  for (let lon = -180; lon <= 180; lon += 30) { const [x] = project(lon, 0); element("path", { d: `M${x},0V500` }, $("grid")); }
  for (let lat = -60; lat <= 60; lat += 30) { const [, y] = project(0, lat); element("path", { d: `M0,${y}H1000` }, $("grid")); }
  fetch("world.json").then(r => { if (!r.ok) throw Error("map"); return r.json(); }).then(polygons => {
    for (const polygon of polygons) {
      const d = polygon.map(ring => ring.map((p, i) => (i ? "L" : "M") + project(p[0], p[1]).join(",")).join("") + "Z").join("");
      element("path", { d, "fill-rule": "evenodd" }, $("land"));
    }
    document.body.dataset.ready = "true"; render();
  }).catch(() => { $("notice").textContent = "离线底图加载失败，请重新打开工具窗口。"; });
})();
