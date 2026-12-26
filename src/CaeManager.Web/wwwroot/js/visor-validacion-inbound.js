// Visor del documento en la pantalla «Validación» de Inbound (VisorDocumentoValidacion.razor).

// Los navegadores que no lo dicen (undefined) se tratan como si tuvieran lector.
export function sinLectorDePdf() {
    return navigator.pdfViewerEnabled === false;
}

// Una imagen dentro de un iframe sale a su tamaño real; aquí se ajusta al ancho del marco. Con un PDF no hace nada.
export function ajustarImagen(iframe) {
    const documento = iframe?.contentDocument;
    if (!documento?.contentType?.startsWith('image/')) return;
    const imagen = documento.images[0];
    if (!imagen) return;
    imagen.style.maxWidth = '100%';
    imagen.style.height = 'auto';
}
