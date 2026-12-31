// El ZIP cifrado viaja por el circuito autorizado. Evitamos convertirlo en un ArrayBuffer
// del tamaño de toda la exportación y comprobamos el tamaño recibido antes de ofrecerlo.
export async function descargar(referencia, nombre, tamano, disponibilidad) {
    const flujo = await referencia.stream();
    const zip = await new Response(flujo, { headers: { 'Content-Type': 'application/zip' } }).blob();
    if (zip.size !== tamano) throw new Error('ZIP incompleto');
    if (!disponibilidad?.isConnected) return false;

    const enlace = document.createElement('a');
    const url = URL.createObjectURL(zip);
    try {
        enlace.href = url;
        enlace.download = nombre;
        enlace.hidden = true;
        document.body.appendChild(enlace);
        enlace.click();
        return true;
    } finally {
        enlace.remove();
        setTimeout(() => URL.revokeObjectURL(url), 60000);
    }
}
