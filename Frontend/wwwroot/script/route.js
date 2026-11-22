let routeMiniMap = null;
let routeMiniLayers = null;
let routeMiniConfig = null;

// The path editor still uses the SVG grid interaction helpers below.
var routeDotNetRef = null;
var panzoom = null;
var gridNode = null;
var prect = null;

function routeInit(obj) {
    routeDotNetRef = obj;
}

function routeDispose() {
    routeDotNetRef = null;
}

function routeDraw(color3, color4) {
    gridNode = document.getElementById("grid");
    if (!gridNode) return;
    panzoom = Panzoom(gridNode, { excludeClass: 'group2', minScale: 0.99, maxScale: 8, roundPixels: true });
    const parent = gridNode.parentElement;
    parent.addEventListener('wheel', panzoom.zoomWithWheel);

    const data = [];
    let xpos = 1;
    let ypos = 1;
    const width = 20;
    const height = 20;
    const size = 30;
    for (let row = 0; row < size; row++) {
        data.push([]);
        for (let column = 0; column < size; column++) {
            data[row].push({ x: xpos, y: ypos, width, height });
            xpos += width;
        }
        xpos = 1;
        ypos += height;
    }

    const grid = d3.select("#grid").select("svg").select(".background");
    const rows = grid.selectAll(".row").data(data).enter().append("g").attr("class", "row");
    rows.selectAll(".square").data(row => row).enter().append("rect")
        .attr("class", "square")
        .attr("x", d => d.x).attr("y", d => d.y)
        .attr("width", d => d.width).attr("height", d => d.height)
        .style("fill", color3).style("stroke-width", "0.5px").style("stroke", color4);
}

function showTooltip(evt, text) {
    const tooltip = document.getElementById("tooltip");
    if (!tooltip) return;
    tooltip.innerHTML = text;
    tooltip.style.display = "block";
    tooltip.style.left = (evt.clientX || evt.pageX) + 10 + 'px';
    tooltip.style.top = (evt.clientY || evt.pageY) + 10 + 'px';
}

function hideTooltip() {
    const tooltip = document.getElementById("tooltip");
    if (tooltip) tooltip.style.display = "none";
}

function pointClick(evt, x, y, i) {
    if (routeDotNetRef != null) routeDotNetRef.invokeMethodAsync('PointClick', x, y, i);
}

function routeFocusAt(payload) {
    if (!panzoom) return;
    const player = document.getElementById("playerloc");
    if (player) {
        prect = player.getBoundingClientRect();
        panzoom.zoomToPoint(panzoom.getScale(), { clientX: prect.left, clientY: prect.top });
    }
}

async function routeMapInit(era, continent, centerX, centerY) {
    try {
    // Forever uses the vanilla-era WorldMapArea bounds, but is not a separate
    // minimap-art era. Reuse the matching pre-Cataclysm map config and tiles.
    const mapEra = era === 'forever' ? 'precata' : era;
    const config = continentConfig(mapEra, continent);
    const container = document.getElementById('route-map');
    if (!config || !container) {
        console.warn('Route mini map cannot initialize', { era, continent, configFound: !!config, containerFound: !!container });
        return;
    }

    if (routeMiniMap) {
        routeMiniMap.remove();
        routeMiniMap = null;
    }

    routeMiniConfig = config;

    const maxWorldSize = Math.max(config.resX, config.resY);
    const mapSize = maxWorldSize * (34133.33333333334 / maxWorldSize);
    const adtSize = mapSize / 64;
    const blpSize = 512;
    const pxPerCoord = adtSize / blpSize;
    const offset = config.offset.min;
    const worldToLatLng = (x, y) => {
        const pxX = (mapSize / 2 - y) / pxPerCoord - (offset.y * adtSize) / pxPerCoord;
        const pxY = (mapSize / 2 - x) / pxPerCoord - (offset.x * adtSize) / pxPerCoord;
        return L.CRS.Simple.pointToLatLng(L.point(pxX, pxY), config.maxZoom);
    };
    const bounds = new L.LatLngBounds(
        L.CRS.Simple.pointToLatLng(L.point(0, config.resY), config.maxZoom),
        L.CRS.Simple.pointToLatLng(L.point(config.resX, 0), config.maxZoom));
    const initialCenter = Number.isFinite(centerX) && Number.isFinite(centerY)
        ? worldToLatLng(centerX, centerY)
        : bounds.getCenter();

    routeMiniMap = L.map(container, {
        center: initialCenter,
        zoom: Math.min(5, config.maxZoom),
        minZoom: 2,
        maxZoom: config.maxZoom,
        crs: L.CRS.Simple,
        zoomControl: false,
        attributionControl: false,
        preferCanvas: true,
        maxBounds: bounds,
        maxBoundsViscosity: 0.8
    });
    routeMiniLayers = L.layerGroup().addTo(routeMiniMap);

    const tileEraName = tileEra(mapEra, continent);
    let tileBase = `${R2_TILE_ROOT}/${tileEraName}`;
    if (mapEra === era && localStorage.getItem('leafletTilesLocal') !== '0') {
        for (const candidate of ['z2x0y0', 'z2x0y1', 'z2x1y0', 'z2x1y1', 'z3x0y0']) {
            try {
                const response = await fetch(`/tiles/${continent}/${candidate}.webp`, {
                    method: 'HEAD', cache: 'no-store'
                });
                if (response.ok) {
                    tileBase = '/tiles';
                    break;
                }
            } catch { /* use the CDN if local tiles cannot be reached */ }
        }
    }

    L.tileLayer(`${tileBase}/${continent}/z{z}x{x}y{y}.webp`, {
        tileSize: 256,
        maxZoom: config.maxZoom,
        maxNativeZoom: config.maxZoom,
        continuousWorld: true,
        bounds,
        noWrap: true
    }).addTo(routeMiniMap);

    routeMiniMap._routeWorldToLatLng = worldToLatLng;

    routeMiniMap.invalidateSize();
    } catch (error) {
        console.error('Route mini map initialization failed', error);
        throw error;
    }
}

function routeMapUpdate(data) {
    if (!routeMiniMap || !routeMiniLayers || !routeMiniConfig) return;
    routeMiniLayers.clearLayers();

    const toLatLng = ([x, y]) => routeMiniMap._routeWorldToLatLng(x, y);
    const player = toLatLng(data.player);
    const playerIcon = L.divIcon({
        className: 'route-player-icon',
        html: `<span style="--route-player-color:${data.playerColor};transform:rotate(${(-data.heading * 180 / Math.PI)}deg)"></span>`,
        iconSize: [18, 18],
        iconAnchor: [9, 9]
    });

    if (data.route.length > 1) {
        L.polyline(data.route.map(toLatLng), {
            color: data.routeColor, weight: 3, opacity: 0.9
        }).addTo(routeMiniLayers);
    }
    if (data.waypoints.length > 1) {
        L.polyline(data.waypoints.map(toLatLng), {
            color: '#54e078', weight: 3, opacity: 0.95
        }).addTo(routeMiniLayers);
    }
    for (const death of data.deaths) {
        L.circleMarker(toLatLng(death), {
            radius: 5, color: '#ff3333', weight: 2, fillColor: '#ff3333', fillOpacity: 0.85
        }).addTo(routeMiniLayers);
    }
    for (const poi of data.pois ?? []) {
        const position = toLatLng(poi.position);
        const color = poi.name === 'Corpse' ? '#f2b544' : poi.color;
        if (poi.radius > 0) {
            const edge = toLatLng([poi.position[0] + poi.radius, poi.position[1]]);
            L.circle(position, {
                radius: routeMiniMap.options.crs.distance(position, edge),
                color, weight: 1, opacity: 0.5, fillOpacity: 0.08
            }).addTo(routeMiniLayers);
        }
        const label = document.createElement('span');
        label.textContent = poi.name;
        L.circleMarker(position, {
            radius: 5, color, weight: 2, fillColor: color, fillOpacity: 0.9
        }).bindTooltip(label).addTo(routeMiniLayers);
    }
    if (data.target) {
        L.circleMarker(toLatLng(data.target), {
            radius: 5, color: data.targetColor, weight: 2, fillColor: data.targetColor, fillOpacity: 0.9
        }).addTo(routeMiniLayers);
    }
    L.marker(player, { icon: playerIcon, keyboard: false, zIndexOffset: 1000 }).addTo(routeMiniLayers);

    if (!routeMiniMap._routeHasInitialView) {
        routeMiniMap.setView(player, Math.min(5, routeMiniConfig.maxZoom));
        routeMiniMap._routeHasInitialView = true;
    } else if (!routeMiniMap.getBounds().contains(player)) {
        routeMiniMap.panTo(player, { animate: false });
    }
}

function routeMapDispose() {
    if (routeMiniMap) {
        routeMiniMap.remove();
        routeMiniMap = null;
    }
    routeMiniLayers = null;
    routeMiniConfig = null;
}

// Keep the Blazor interop entry points explicit on window. This also makes a
// missing/stale static asset easy to distinguish from a map tile loading issue.
window.routeMapInit = routeMapInit;
window.routeMapUpdate = routeMapUpdate;
window.routeMapDispose = routeMapDispose;
