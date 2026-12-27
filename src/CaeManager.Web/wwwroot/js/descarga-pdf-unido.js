// Descarga de un PDF generado en el circuito: el unido de «Unir PDF», cada tramo de «Dividir un PDF» y el carné del Trabajador (Inbound, AF-04); también la lista de evacuación de la portería, que es texto. El contenido lo genera el circuito de Blazor y no existe en ningún
// endpoint: llega por un DotNetStreamReference y se entrega como un fichero local del navegador, sin pasar por otra ruta.
// Solo presentación: ningún dato de negocio se guarda aquí.

export async function descargarPdf(nombre, referencia) {
    guardar(nombre || 'unido.pdf', await referencia.arrayBuffer(), 'application/pdf');
}

// La descarga en dos pasos: el fichero se lee aquí y se entrega en una segunda llamada, que solo hace el circuito si su vista
// sigue vigente, y que no entrega nada si la sección que la pidió ya no está en el documento.
export function prepararPdf(referencia) {
    return prepararFichero(referencia, 'application/pdf');
}

export async function prepararFichero(referencia, tipo) {
    const buffer = await referencia.arrayBuffer();
    const descargar = (nombre, seccion) => {
        if (seccion?.isConnected) guardar(nombre, buffer, tipo);
    };
    return { descargar, descargarPdf: descargar };
}

function guardar(nombre, buffer, tipo) {
    const blob = new Blob([buffer], { type: tipo });
    const url = URL.createObjectURL(blob);
    const enlace = document.createElement('a');
    enlace.href = url;
    enlace.download = nombre;
    enlace.style.display = 'none';
    document.body.appendChild(enlace);
    enlace.click();
    enlace.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
}
