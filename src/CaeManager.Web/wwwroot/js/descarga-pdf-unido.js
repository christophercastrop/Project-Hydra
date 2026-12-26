// Descarga de un PDF generado en el circuito: el unido de «Unir PDF», cada tramo de «Dividir un PDF» y el carné del Trabajador (Inbound, AF-04). El contenido lo genera el circuito de Blazor y no existe en ningún
// endpoint: llega por un DotNetStreamReference y se entrega como un fichero local del navegador, sin pasar por otra ruta.
// Solo presentación: ningún dato de negocio se guarda aquí.

export async function descargarPdf(nombre, referencia) {
    guardarPdf(nombre, await referencia.arrayBuffer());
}

export async function prepararPdf(referencia) {
    const buffer = await referencia.arrayBuffer();
    return {
        descargarPdf(nombre, seccion) {
            if (seccion?.isConnected) guardarPdf(nombre, buffer);
        }
    };
}

function guardarPdf(nombre, buffer) {
    const blob = new Blob([buffer], { type: 'application/pdf' });
    const url = URL.createObjectURL(blob);
    const enlace = document.createElement('a');
    enlace.href = url;
    enlace.download = nombre || 'unido.pdf';
    enlace.style.display = 'none';
    document.body.appendChild(enlace);
    enlace.click();
    enlace.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
}
