// Primer pintado del modo compacto del menú lateral. Va en <head>, síncrono y mínimo, para que
// la barra nazca ya con su ancho y no parpadee de 260px a 64px cuando carga menu-lateral.js (que
// va al final y es quien lo mantiene después; lee la misma clave).
// La misma función decide el primer pintado y si menu-lateral.js puede guardar el cambio.
// La ruta {Id:guid} también admite identificadores sin guiones y entre llaves o paréntesis.
function enFichaValidacion() {
    const ruta = /^\/inbound\/validacion\/([^/]+)\/?$/i.exec(location.pathname);
    if (!ruta) return false;
    let id;
    try { id = decodeURIComponent(ruta[1]).trim(); }
    catch { return false; }
    if (/^[0-9a-f]{32}$/i.test(id)) return true;
    // Formato hexadecimal X de Guid.
    if (/^\{0x[0-9a-f]{1,8},(?:0x[0-9a-f]{1,4},){2}\{(?:0x[0-9a-f]{1,2},){7}0x[0-9a-f]{1,2}\}\}$/i.test(id.replace(/\s/g, ''))) return true;
    if ((id.startsWith('{') && id.endsWith('}')) || (id.startsWith('(') && id.endsWith(')'))) {
        id = id.slice(1, -1);
    }
    return /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(id);
}

try {
    if (enFichaValidacion() || localStorage.getItem('hydra-menu-compacto') === '1') {
        document.documentElement.setAttribute('data-menu-compacto', '');
    }
} catch {
    // Sin almacenamiento: barra ancha, que es el valor por defecto.
}
