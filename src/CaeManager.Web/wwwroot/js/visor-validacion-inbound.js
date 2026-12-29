// Visor del documento en la pantalla «Validación» de Inbound (VisorDocumentoValidacion.razor).

// Los navegadores que no lo dicen (undefined) se tratan como si tuvieran lector.
export function sinLectorDePdf() {
    return navigator.pdfViewerEnabled === false;
}

// El servidor identifica el tipo. El lector de PDF puede ser opaco incluso para la página que lo aloja.
// Tras load solo sabemos que sigue el marco. La persona confirma lo que ha visto.
export async function contenidoVisible(iframe, esImagen) {
    if (!iframe?.isConnected) return false;
    if (!esImagen) return !sinLectorDePdf();

    const doc = iframe.contentDocument;
    if (!['image/jpeg', 'image/png'].includes(doc?.contentType)) return false;
    const imagen = doc.images[0];
    if (!imagen) return false;
    imagen.style.maxWidth = '100%';
    imagen.style.height = 'auto';
    try {
        await imagen.decode();
        return iframe.isConnected && imagen.naturalWidth > 0 && imagen.naturalHeight > 0 && iframe.contentDocument === doc;
    } catch {
        return false;
    }
}
