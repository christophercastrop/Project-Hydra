import { descargar } from './descarga-archivo.js';

// Con download el navegador guardaría el HTML de confirmación en lugar de mostrarlo.
document.addEventListener('click', async evento => {
    const enlace = evento.target.closest?.('a[download]');
    if (!enlace || evento.defaultPrevented || enlace.origin !== location.origin ||
        !/^\/(visitas\/[a-f0-9-]+\/paquete-documental\.zip|documentos\/[a-f0-9-]+\/archivo)$/i.test(enlace.pathname)) return;
    evento.preventDefault();
    const resultado = await descargar(enlace.pathname + enlace.search, enlace.download);
    if (!resultado.ok) window.alert(resultado.mensaje || 'No se ha podido descargar el archivo.');
});
