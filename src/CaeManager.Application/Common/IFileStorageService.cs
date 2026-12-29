using CaeManager.Application.Common.Archivos;

namespace CaeManager.Application.Common;

/// <summary>
/// Almacenamiento de archivos adjuntos (PDFs de Documento). La implementación
/// real vive en Infrastructure — hoy sobre disco local, preparada para
/// cambiar a almacenamiento en la nube sin tocar Application ni Presentation
/// (ver Project-Hydra-Negocio/tecnico/ARCHITECTURE.md, "Archivos").
/// </summary>
public interface IFileStorageService
{
    /// <summary>
    /// Control previo al procesamiento o envío del original. El almacén con antivirus rechaza todo salvo limpio.
    /// El llamador conserva el flujo y debe volver a situarlo al inicio antes de reutilizarlo.
    /// </summary>
    Task ExigirAnalisisAsync(Stream contenido, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Antes de la purga documental. Los almacenes sobre volumen exigen su identidad si se configuró el montaje.</summary>
    Task VerificarVolumenAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Guarda el contenido y devuelve una clave opaca única por llamada para recuperarlo después.
    /// La clave nunca se reutiliza, aunque se vuelva a guardar el mismo nombre o contenido.
    /// Un <see cref="FlujoConReservaDeGuardado"/> (el PDF de un formulario de Información del Centro que se publica) trae ya
    /// la reserva de todo el guardado, cifrado incluido: la implementación real lo cifra sin copiarlo ni reservar más.
    /// </summary>
    Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default);

    /// <summary>
    /// Como <see cref="GuardarAsync"/>, pero entrega la clave a <paramref name="antesDeEscribir"/> cuando el archivo todavía
    /// no existe. Quien llama la deja anotada en la base, y así ninguna caída deja un archivo del que no se sepa nada. Si la
    /// anotación falla, no se escribe y la excepción llega a quien llama. La clave la sigue generando el almacén. Esta
    /// implementación por defecto, que solo usan los dobles de prueba, avisa después de guardar.
    /// </summary>
    async Task<string> GuardarApuntandoAsync(
        Stream contenido, string nombreArchivoOriginal, Func<string, CancellationToken, Task> antesDeEscribir,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(antesDeEscribir);
        var clave = await GuardarAsync(contenido, nombreArchivoOriginal, cancellationToken);
        await antesDeEscribir(clave, cancellationToken);
        return clave;
    }

    /// <summary>
    /// Como <see cref="GuardarAsync"/>, para un contenido que quien llama ya tiene entero en memoria y cubierto por su propia
    /// reserva del presupuesto (<see cref="IPresupuestoMemoriaDocumentos"/>) solo para el claro, que conserva durante toda la
    /// llamada. Hoy no tiene llamadores de producción: Información del Centro, que la usaba, presta la reserva completa con
    /// <see cref="FlujoConReservaDeGuardado"/>. La implementación real cifra el propio
    /// <paramref name="contenido"/>, sin copiarlo ni ponerlo a cero (sigue siendo de quien llama, que lo retiene con su
    /// reserva), así que solo reserva lo que añade el cifrado. Y no espera hueco: esperar con la reserva de quien llama
    /// retenida haría que varias operaciones se esperasen entre sí hasta agotar el plazo. Esta implementación por defecto, que
    /// solo usan los dobles de prueba, lo guarda como un flujo con <see cref="GuardarAsync"/>.
    /// </summary>
    /// <exception cref="PresupuestoMemoriaAgotadoException">Sin hueco ahora mismo para el cifrado: no se escribe nada.</exception>
    async Task<string> GuardarContenidoReservadoAsync(
        byte[] contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contenido);
        await using var flujo = new MemoryStream(contenido, writable: false);
        return await GuardarAsync(flujo, nombreArchivoOriginal, cancellationToken);
    }

    /// <summary>
    /// Abre el archivo descifrado. El flujo devuelto retiene memoria del presupuesto del proceso
    /// (<see cref="IPresupuestoMemoriaDocumentos"/>) hasta que se cierra: quien lo abre lo cierra
    /// en todos los caminos (<c>await using</c>, o <c>Results.File</c>, que lo cierra al servirlo),
    /// y conviene cerrarlo en cuanto se ha copiado.
    /// </summary>
    /// <exception cref="FileNotFoundException">No existe o no es del Tenant activo.</exception>
    /// <exception cref="PresupuestoMemoriaAgotadoException">Sin hueco en el presupuesto de memoria: transitorio.</exception>
    Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default);

    /// <summary>
    /// Como <see cref="AbrirAsync"/>, pero solo si el archivo no pasa de <paramref name="maximoBytes"/> en claro. La
    /// implementación real lo comprueba con el tamaño almacenado, antes de reservar memoria, leer o descifrar nada
    /// (OWASP API4:2023): un archivo que no cabe no llega a cargarse. Esta implementación por defecto, que solo usan los
    /// dobles de prueba, abre y mide después.
    /// </summary>
    /// <exception cref="ArchivoAlmacenadoDemasiadoGrandeException">Pasa de <paramref name="maximoBytes"/>.</exception>
    /// <exception cref="PresupuestoMemoriaAgotadoException">
    /// Sin hueco ahora mismo en el presupuesto de memoria: a diferencia de <see cref="AbrirAsync"/>, la implementación real no
    /// espera hueco, porque quien abre con tope retiene ya otras reservas de la misma operación.
    /// </exception>
    async Task<Stream> AbrirHastaAsync(string identificador, long maximoBytes, CancellationToken cancellationToken = default)
    {
        var flujo = await AbrirAsync(identificador, cancellationToken);
        if (!flujo.CanSeek || flujo.Length <= maximoBytes)
            return flujo;

        await flujo.DisposeAsync();
        throw new ArchivoAlmacenadoDemasiadoGrandeException();
    }

    /// <summary>
    /// ¿Está la clave en el almacén del Tenant activo? Es exactamente lo contrario de que <see cref="AbrirAsync"/> lance
    /// <see cref="FileNotFoundException"/> (no existe o no es del Tenant activo), pero la implementación real lo responde sin
    /// reservar memoria, leer ni descifrar. Esta implementación por defecto, que solo usan los dobles de prueba, abre y cierra.
    /// </summary>
    async Task<bool> ExisteAsync(string identificador, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var flujo = await AbrirAsync(identificador, cancellationToken);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Como <see cref="ExisteAsync"/>, pero distingue «no está» de «no se ha podido mirar»: con el almacén sin montar o sin
    /// permiso, <see cref="ExisteAsync"/> responde que no está. No lanza por un fallo del almacén. Esta implementación por
    /// defecto, que solo usan los dobles de prueba, traduce <see cref="ExisteAsync"/>.
    /// </summary>
    async Task<DisponibilidadArchivo> ConsultarDisponibilidadAsync(string identificador, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ExisteAsync(identificador, cancellationToken) ? DisponibilidadArchivo.Disponible : DisponibilidadArchivo.Ausente;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return DisponibilidadArchivo.SinComprobar;
        }
    }

    /// <summary>
    /// Borra el archivo de forma definitiva. Existe para la supresión por
    /// retención (Project-Hydra-Negocio/tecnico/RGPD-TRATAMIENTO-DATOS.md § 5): el dato personal de un
    /// Documento está dentro del PDF, así que limpiar la fila sin borrar el
    /// fichero dejaría la supresión en apariencia.
    ///
    /// No falla si el archivo ya no está: la operación describe un estado
    /// final —"que no exista"—, y hacerla fallar por eso obligaría a cada
    /// llamador a distinguir un caso que le da igual.
    /// </summary>
    Task EliminarAsync(string identificador, CancellationToken cancellationToken = default);

    /// <summary>Tras confirmar una purga, los almacenes persistentes comprueban si un intento previo ya borró.</summary>
    Task EliminarTrasPurgaAsync(string identificador, CancellationToken cancellationToken) =>
        EliminarAsync(identificador, cancellationToken);

    /// <summary>Permite deshacer solo esta escritura hasta confirmar la transacción, aunque cambie el Tenant activo.</summary>
    async Task<(string Clave, Func<Task> Deshacer)> GuardarReversibleAsync(
        byte[] contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
    {
        var clave = await GuardarContenidoReservadoAsync(contenido, nombreArchivoOriginal, cancellationToken);
        return (clave, () => EliminarAsync(clave, CancellationToken.None));
    }
}

/// <summary>El archivo almacenado pasa del tope que pidió quien lo abre (<see cref="IFileStorageService.AbrirHastaAsync"/>).</summary>
public sealed class ArchivoAlmacenadoDemasiadoGrandeException()
    : InvalidOperationException("El archivo almacenado pasa del tamaño máximo que se puede abrir aquí.");
