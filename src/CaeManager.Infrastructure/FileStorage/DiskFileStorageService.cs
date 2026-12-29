using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Common;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.FileStorage;

/// <summary>
/// Almacenamiento sobre disco local, particionado por tenant (ver
/// Project-Hydra-Negocio/tecnico/docs/MULTITENANCY.md § 4.6 y Project-Hydra-Negocio/tecnico/PLAN-MIGRACION-MULTITENANT.md § 5, Etapa 4):
/// todo archivo nuevo se guarda bajo <c>{tenantId}/{archivo}</c>, nunca en la
/// carpeta plana. Registrado como Scoped (antes Singleton) precisamente para
/// poder depender de <see cref="ITenantActual"/>, que es scoped por
/// naturaleza — inyectar un servicio scoped en un singleton sería una
/// dependencia cautiva (capturaría el primer tenant resuelto para siempre).
///
/// <b>Cifrado en reposo</b> (P1-12 de Project-Hydra-Negocio/MATURITY_REVIEW.md): el
/// contenido se cifra con <see cref="IDataProtector"/> antes de escribirse a
/// disco — mismo mecanismo que ya protege las credenciales de plataformas
/// externas en <c>CaeManagerDbContext</c> y las propias claves de Data
/// Protection (envueltas con KMS, ver <c>DataProtectionKmsOptions</c>). Era
/// el dato más sensible del sistema sin cifrar: estos archivos son PDFs de
/// reconocimientos médicos y otra documentación de trabajadores, categoría
/// especial del art. 9 RGPD.
///
/// El fichero se lee entero en memoria para cifrar/descifrar — no hay API de
/// streaming en <see cref="IDataProtector"/> y los documentos de este
/// sistema están acotados a 10 MB (ver <c>LimitesArchivoSubido.TamanoMaximoBytes</c>
/// en Application). Las lecturas y escrituras descuentan del presupuesto de memoria
/// del proceso (<see cref="IPresupuestoMemoriaDocumentos"/>); la lectura conserva
/// su reserva hasta que se cierra el flujo devuelto. Un contenido que quien llama ya
/// retiene con su propia reserva se cifra sin copiarlo
/// (<see cref="GuardarContenidoReservadoAsync"/>). Si la reserva incluye el cifrado
/// (<see cref="FlujoConReservaDeGuardado"/>), no se pide memoria adicional.
///
/// <b>Formato versionado (v2)</b>: todo archivo nuevo se escribe con la marca
/// <c>CAEBLOBv2</c> delante del payload protegido. Existe para deshacer una
/// ambigüedad que era una vulnerabilidad: sin marca, la única forma de saber
/// si un fichero estaba cifrado era intentar descifrarlo, y por tanto
/// cualquier <see cref="CryptographicException"/> tenía que interpretarse
/// como "esto era legado en claro" y servirse tal cual. Eso confunde cuatro
/// situaciones muy distintas —legado, clave equivocada, corrupción y
/// manipulación— y hace que un ciphertext alterado se entregue como
/// contenido legítimo, anulando la autenticidad que aporta Data Protection.
///
/// Con la marca, un archivo v2 se sabe cifrado antes de tocarlo, así que un
/// <c>Unprotect</c> fallido es lo que de verdad es —integridad rota— y
/// <b>falla cerrado</b>: nunca se sirve el contenido, y se emite alerta
/// operativa porque manipulación o pérdida de clave son incidentes, no
/// errores de usuario.
///
/// La clave se deriva <b>por tenant</b> (el tenant entra como propósito
/// adicional del protector), de modo que el aislamiento entre tenants deja de
/// depender solo de la ruta del fichero y pasa a estar también en la
/// criptografía: un archivo de otro tenant no se descifra ni aunque se
/// consiguiera leer su ruta.
///
/// <b>Compatibilidad con lo ya escrito</b>: un fichero SIN la marca se intenta
/// descifrar con el protector global v1 (autenticado). Si eso falla, por
/// defecto se sigue sirviendo tal cual como legado en claro —así ninguna
/// descarga existente se rompe ni hace falta migración—, pero ya no en
/// silencio: emite una alerta operativa crítica, igual que un v2 que no supera
/// la verificación, porque un fichero así no se distingue de uno manipulado en
/// el volumen ni de un v1 cuya clave se perdió. Con
/// <see cref="DiskFileStorageServiceOptions.RechazarLegadoEnClaro"/> a
/// <c>true</c>, esa rama falla cerrado. La ambigüedad queda acotada a lo
/// escrito antes de esta versión: un archivo legado pasa a v2 la próxima vez
/// que algo lo reescriba. Cada lectura legada deja un aviso, de modo que
/// "¿quedan blobs legados?" pasa a ser una pregunta medible en vez de una
/// suposición — que es lo que hace falta antes de poder retirar la rama
/// legada del todo.
/// </summary>
public class DiskFileStorageService : IFileStorageService
{
    /// <summary>
    /// Prefijo de los archivos escritos con el formato v2. No puede colisionar
    /// con nada legado: un documento en claro empieza por su propia firma
    /// (<c>%PDF-</c>, JPEG, PNG) y un payload de Data Protection empieza por
    /// su cabecera binaria, nunca por texto ASCII.
    /// </summary>
    private static readonly byte[] MarcaFormatoV2 = "CAEBLOBv2:"u8.ToArray();

    private readonly string _rutaBase;
    private readonly Guid? _volumen;
    private readonly IAnalizadorAntivirusLocal? _antivirus;
    private readonly bool _exigirAntivirus;
    private readonly ITenantActual _tenantActual;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly IDataProtector _protectorLegado;
    private readonly IAlertaOperativa _alertaOperativa;
    private readonly ILogger<DiskFileStorageService> _logger;
    private readonly bool _rechazarLegadoEnClaro;
    private readonly IPresupuestoMemoriaDocumentos _presupuestoMemoria;

    public DiskFileStorageService(
        IOptions<DiskFileStorageServiceOptions> opciones,
        IHostEnvironment entorno,
        ITenantActual tenantActual,
        IDataProtectionProvider dataProtectionProvider,
        IAlertaOperativa alertaOperativa,
        ILogger<DiskFileStorageService> logger,
        IPresupuestoMemoriaDocumentos presupuestoMemoria,
        IAnalizadorAntivirusLocal? antivirus = null)
    {
        _antivirus = antivirus;
        _exigirAntivirus = opciones.Value.ExigirAntivirus || antivirus is not null;
        _presupuestoMemoria = presupuestoMemoria;
        _dataProtectionProvider = dataProtectionProvider;
        _alertaOperativa = alertaOperativa;
        _logger = logger;
        _rutaBase = Path.IsPathRooted(opciones.Value.Ruta)
            ? opciones.Value.Ruta
            : Path.Combine(entorno.ContentRootPath, opciones.Value.Ruta);
        _rechazarLegadoEnClaro = opciones.Value.RechazarLegadoEnClaro;
        _tenantActual = tenantActual;
        // Nombre sin cambiar: renombrarlo rompería el descifrado de los
        // archivos ya escritos con él (mismo criterio que los protectores de
        // credenciales en CaeManagerDbContext). Solo se usa para leer lo que
        // no lleva marca; nada nuevo se escribe ya con él.
        _protectorLegado = dataProtectionProvider.CreateProtector("CaeManager.Archivos.v1");

        _volumen = opciones.Value.IdVolumen ?? (opciones.Value.ExigirIdentidadVolumen ? Guid.Empty : null);
        if (_volumen is null)
            Directory.CreateDirectory(_rutaBase);
    }

    public async Task ExigirAnalisisAsync(Stream contenido, CancellationToken cancellationToken)
    {
        if (!_exigirAntivirus) return;
        cancellationToken.ThrowIfCancellationRequested();
        if (_antivirus is null)
            throw new AnalisisAntivirusException(ResultadoAntivirus.Indisponible);

        ResultadoAntivirus resultado;
        try
        {
            resultado = await _antivirus.AnalizarAsync(contenido, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (resultado == ResultadoAntivirus.Limpio && contenido.CanSeek && contenido.Position != contenido.Length)
                resultado = ResultadoAntivirus.Indisponible;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // No propagar texto del motor que pueda contener fragmentos del original.
            throw new AnalisisAntivirusException(ResultadoAntivirus.Indisponible);
        }

        if (resultado != ResultadoAntivirus.Limpio)
            throw new AnalisisAntivirusException(resultado == ResultadoAntivirus.Deteccion
                ? resultado : ResultadoAntivirus.Indisponible);
    }

    private async Task ComprobarContenidoAsync(byte[] contenido, CancellationToken cancellationToken)
    {
        if (!_exigirAntivirus) return;
        using var flujo = new MemoryStream(contenido, writable: false);
        await ExigirAnalisisAsync(flujo, cancellationToken);
    }

    public async Task VerificarVolumenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_volumen is not null)
            await Task.Run(ExigirVolumen, cancellationToken).WaitAsync(PlazoConsulta, cancellationToken);
    }

    // Sin caché ni creación automática. Una ruta recreada por el sistema no acredita el montaje.
    private void ExigirVolumen()
    {
        if (_volumen is not { } esperado) return;
        try
        {
            var ruta = Path.Combine(_rutaBase, ".talveg-volumen");
            if (esperado != Guid.Empty && !File.GetAttributes(ruta).HasFlag(FileAttributes.ReparsePoint))
            {
                using var marca = File.OpenRead(ruta);
                Span<byte> bytes = stackalloc byte[32];
                marca.ReadExactly(bytes);
                if (marca.ReadByte() == -1 && bytes.SequenceEqual(System.Text.Encoding.ASCII.GetBytes(esperado.ToString("N"))))
                    return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Una marca ausente no debe convertirse en FileNotFoundException del documento.
        }
        throw new IOException("No se pudo verificar la identidad del volumen documental.");
    }

    public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
        GuardarFlujoAsync(contenido, nombreArchivoOriginal, antesDeEscribir: null, cancellationToken);

    public Task<string> GuardarApuntandoAsync(
        Stream contenido, string nombreArchivoOriginal, Func<string, CancellationToken, Task> antesDeEscribir,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(antesDeEscribir);
        return GuardarFlujoAsync(contenido, nombreArchivoOriginal, antesDeEscribir, cancellationToken);
    }

    private async Task<string> GuardarFlujoAsync(
        Stream contenido, string nombreArchivoOriginal, Func<string, CancellationToken, Task>? antesDeEscribir, CancellationToken cancellationToken)
    {
        var tenantId = TenantParaGuardar();

        if (contenido is FlujoConReservaDeGuardado reservado)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await CifrarYEscribirAsync(tenantId, nombreArchivoOriginal, reservado.TomarContenido(), antesDeEscribir, cancellationToken);
        }

        // Seguimiento de S-C-3 (ASVS 4.0.3 V12.1.1): el claro y el cifrado viven a
        // la vez en memoria —Data Protection no cifra en flujo y el formato v2 es
        // marca + un único payload protegido—, así que ambos se reservan del
        // presupuesto del proceso antes de existir y se devuelven al terminar, con
        // éxito o sin él.
        var reservas = new List<ReservaMemoriaDocumentos>(capacity: 4);
        byte[]? claro = null;
        byte[] cifrado;
        try
        {
            claro = await LeerEnteroReservandoAsync(contenido, reservas, cancellationToken);
            await ComprobarContenidoAsync(claro, cancellationToken);
            cifrado = ProtectorDeTenant(tenantId).Protect(claro);
        }
        catch
        {
            LiberarReservas(reservas);
            throw;
        }
        finally
        {
            // Contenido de un documento de Trabajador: no se deja en el montículo
            // más tiempo del necesario.
            if (claro is not null)
                CryptographicOperations.ZeroMemory(claro);
        }

        try
        {
            return await EscribirCifradoAsync(tenantId, nombreArchivoOriginal, cifrado, antesDeEscribir, cancellationToken);
        }
        finally
        {
            LiberarReservas(reservas);
        }
    }

    /// <summary>
    /// <see cref="IFileStorageService.GuardarContenidoReservadoAsync"/>: cifra el propio <paramref name="contenido"/>, que
    /// quien llama retiene con su reserva, sin copiarlo ni ponerlo a cero, así que solo reserva el cifrado y la copia
    /// intermedia del cifrador (<see cref="FactorCifradoSinCopia"/>). Lo reserva sin esperar
    /// (<see cref="IPresupuestoMemoriaDocumentos.TryReservar"/>), igual que <see cref="AbrirHastaAsync"/>: quien llama ya
    /// retiene la suya. Con el presupuesto al mínimo (80 MiB) y cinco reservas de 10 MiB retenidas, un guardado de 10 MiB por
    /// esta vía pide 20 MiB más 4 KiB y cabe; por <see cref="GuardarAsync"/> pediría 30 MiB más 4 KiB y esperaría hasta
    /// rechazarse. La generación del Tenant TEC usa esta vía. Información del Centro presta la reserva completa con
    /// <see cref="FlujoConReservaDeGuardado"/>.
    /// </summary>
    public async Task<string> GuardarContenidoReservadoAsync(
        byte[] contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contenido);
        var tenantId = TenantParaGuardar();
        cancellationToken.ThrowIfCancellationRequested();

        if (!_presupuestoMemoria.TryReservar(FactorCifradoSinCopia * contenido.LongLength + MargenCifradoBytes, out var reserva))
            throw new PresupuestoMemoriaAgotadoException();

        try
        {
            return await CifrarYEscribirAsync(tenantId, nombreArchivoOriginal, contenido, antesDeEscribir: null, cancellationToken);
        }
        finally
        {
            reserva.Dispose();
        }
    }

    public async Task<(string Clave, Func<Task> Deshacer)> GuardarReversibleAsync(
        byte[] contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default)
    {
        // La clave la acaba de crear el almacén. La compensación no acepta rutas del llamador.
        var clave = await GuardarContenidoReservadoAsync(contenido, nombreArchivoOriginal, cancellationToken);
        var ruta = Path.Combine(_rutaBase, clave);
        return (clave, DeshacerAsync);

        Task DeshacerAsync()
        {
            ExigirVolumen();
            File.Delete(ruta);
            return Task.CompletedTask;
        }
    }

    private async Task<string> CifrarYEscribirAsync(
        Guid tenantId, string nombre, byte[] contenido, Func<string, CancellationToken, Task>? antesDeEscribir, CancellationToken cancellationToken)
    {
        await ComprobarContenidoAsync(contenido, cancellationToken);
        return await EscribirCifradoAsync(tenantId, nombre, ProtectorDeTenant(tenantId).Protect(contenido), antesDeEscribir, cancellationToken);
    }

    private Guid TenantParaGuardar() => _tenantActual.TenantId
        ?? throw new InvalidOperationException("No se puede guardar un archivo sin un tenant resuelto.");

    /// <summary>Escribe la marca y el cifrado en una clave nueva de la carpeta del Tenant y devuelve el identificador.</summary>
    private async Task<string> EscribirCifradoAsync(
        Guid tenantId, string nombreArchivoOriginal, byte[] cifrado, Func<string, CancellationToken, Task>? antesDeEscribir,
        CancellationToken cancellationToken)
    {
        var carpetaTenant = CarpetaDeTenant(tenantId);
        ExigirVolumen();
        Directory.CreateDirectory(Path.Combine(_rutaBase, carpetaTenant));

        // Un nombre recibido puede conservar sufijos de una escritura temporal.
        // Ese espacio de nombres queda reservado al temporal, nunca al definitivo.
        var extension = NombreArchivoDefinitivo.Extension(nombreArchivoOriginal);
        var nombreArchivo = $"{Guid.NewGuid():N}{extension}";
        var identificador = $"{carpetaTenant}/{nombreArchivo}";
        var rutaCompleta = Path.Combine(_rutaBase, carpetaTenant, nombreArchivo);

        // La clave ya es definitiva y en disco no hay nada, ni el temporal: si esto falla, no queda rastro que limpiar.
        if (antesDeEscribir is not null)
            await antesDeEscribir(identificador, cancellationToken);

        // Marca delante: lo que hace que al leerlo se sepa que está cifrado
        // sin tener que deducirlo de que el descifrado funcione. Se escriben una
        // detrás de otra en el temporal, sin componerlas antes en un tercer
        // búfer: el fichero resultante es byte a byte el mismo.
        // Escritura atómica: se escribe primero a un temporal en la MISMA
        // carpeta (mismo volumen, condición para que el rename sea atómico
        // en vez de una copia) y solo se publica con File.Move al terminar.
        // Sin esto, un proceso interrumpido a mitad de WriteAllBytesAsync
        // (OOM del contenedor, kill -9, caída del host) deja en la ruta
        // final un fichero truncado que ya sería servible en cuanto el
        // identificador se devolviera — salvo que la interrupción sea
        // anterior a ese punto, en cuyo caso el fichero queda huérfano y sin
        // fila propietaria. Eso NO está compensado en general: solo existe
        // limpieza de huérfanos para los dos llamadores de la ingesta de
        // webhooks (ver CompensacionBlobsHuerfanosIngesta) — el resto de los
        // llamadores de GuardarAsync no tiene ese mecanismo. Con el
        // temporal, si el proceso se interrumpe antes del Move queda como
        // mucho el `.tmp` huérfano y la ruta final no existe.
        //
        // Antes del Move se vuelca a disco el contenido del temporal
        // (Flush(flushToDisk: true)), para que el nombre definitivo no se dé
        // a datos que solo estén en la caché del sistema operativo. Ese
        // volcado cubre el contenido, no el cambio de nombre: después del Move
        // se vuelcan la carpeta del Tenant y la base, que tiene el nombre de la
        // carpeta. Solo entonces se devuelve el identificador, para que una
        // caída del servidor no deje una fila confirmada sin su archivo. La
        // carpeta que contiene la base no se vuelca: la base se crea al
        // preparar el almacén, no en cada guardado.
        var rutaTemporal = $"{rutaCompleta}.tmp-{Guid.NewGuid():N}";
        var publicado = false;
        try
        {
            // Sin búfer (bufferSize 0): la marca y el cifrado ya están enteros en memoria y se escriben directamente. Un búfer
            // de escritura sería memoria fuera de la reserva del guardado (80 KiB con el tamaño habitual), que con un PDF
            // pequeño pasaría de todo lo reservado (revisión Codex de la #446).
            ExigirVolumen();
            await using (var salida = new FileStream(rutaTemporal, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, bufferSize: 0, FileOptions.Asynchronous))
            {
                await salida.WriteAsync(MarcaFormatoV2, cancellationToken);
                await salida.WriteAsync(cifrado, cancellationToken);
                // Síncrono: no hay variante asíncrona del volcado a disco. Si falla, el temporal se retira como en
                // cualquier otro fallo de escritura y el nombre definitivo no llega a existir.
                salida.Flush(flushToDisk: true);
            }
            ExigirVolumen();
            File.Move(rutaTemporal, rutaCompleta);
            publicado = true;
            VolcarNombres(Path.Combine(_rutaBase, carpetaTenant));
        }
        catch
        {
            // Publicado y sin volcar: quien llama recibe el fallo y no conoce la clave, así que el archivo no puede quedarse.
            if (publicado)
                try { ExigirVolumen(); File.Delete(rutaCompleta); }
                catch { /* best-effort, como el temporal: queda sin dueño, no se enmascara el error original */ }
            // El borrado del temporal es limpieza best-effort: si él mismo
            // falla (bloqueo transitorio, antivirus) no puede sustituir a la
            // excepción original — eso ocultaría la causa real del fallo de
            // guardado detrás de un fallo de borrado que no es la noticia.
            try { ExigirVolumen(); if (File.Exists(rutaTemporal)) File.Delete(rutaTemporal); }
            catch { /* best-effort: el temporal queda huérfano, no se enmascara el error original */ }
            throw;
        }

        return identificador;
    }

    /// <summary>Cómo se vuelca una carpeta. Solo las pruebas lo cambian.</summary>
    internal Func<string, bool> VolcarCarpeta { get; init; } = SincronizacionDeCarpeta.Volcar;

    private static int _avisadoSinVolcado;

    /// <summary>
    /// La base se vuelca siempre y no solo al estrenar la carpeta: otro guardado simultáneo pudo crearla y no haberla volcado aún.
    /// Un fallo es un fallo del guardado. Donde no se puede volcar se sigue, y en Linux se avisa una vez por proceso.
    /// </summary>
    private void VolcarNombres(string carpetaDelTenant)
    {
        var volcado = VolcarCarpeta(carpetaDelTenant) & VolcarCarpeta(_rutaBase);
        if (!volcado && OperatingSystem.IsLinux() && Interlocked.Exchange(ref _avisadoSinVolcado, 1) == 0)
            _logger.LogWarning(
                "El sistema de archivos del almacén no permite volcar carpetas a disco: una caída del servidor podría perder el nombre de un archivo recién guardado.");
    }

    /// <summary>
    /// Lo que Data Protection añade al claro (cabecera, IV, relleno y MAC): unos
    /// cientos de bytes; 4 KiB lo cubre con holgura.
    /// </summary>
    private const int MargenCifradoBytes = FlujoConReservaDeGuardado.MargenCifradoBytes;

    /// <summary>
    /// Veces el claro que un guardado tiene a la vez en memoria: el claro, el cifrado
    /// y la copia intermedia que el cifrador gestionado de Data Protection (el de
    /// Linux) puede hacer antes de componer su salida. Es una cota, no una medida.
    /// </summary>
    private const int FactorClaroYCifrado = FlujoConReservaDeGuardado.FactorClaroYCifrado;

    /// <summary>
    /// Lo mismo sin el claro, para un contenido que ya cubre la reserva de quien llama: el cifrado y la copia intermedia.
    /// </summary>
    private const int FactorCifradoSinCopia = FactorClaroYCifrado - 1;

    /// <summary>Paso de reserva cuando el origen no dice cuánto trae.</summary>
    private const int TrozoReservaBytes = 1024 * 1024;

    /// <summary>
    /// Lee el origen entero a un único <c>byte[]</c> del tamaño exacto, después de
    /// reservar lo que van a ocupar el claro y el cifrado que saldrá de él. Si el
    /// origen sabe su longitud, las dos cosas se reservan juntas y de una vez —una
    /// sola reserva, para que dos escrituras a medias no se bloqueen la una a la
    /// otra esperando la segunda— y se lee sin copias intermedias. Si no, se lee
    /// por trozos a un <see cref="MemoryStream"/> reservando cada crecimiento antes
    /// de que ocurra; con mucha concurrencia eso puede acabar en rechazo al vencer
    /// la espera, nunca en un bloqueo indefinido.
    /// </summary>
    private async Task<byte[]> LeerEnteroReservandoAsync(
        Stream contenido, List<ReservaMemoriaDocumentos> reservas, CancellationToken cancellationToken)
    {
        if (contenido.CanSeek)
        {
            var restante = Math.Max(0, contenido.Length - contenido.Position);
            if (restante > Array.MaxLength)
                throw new InvalidOperationException("El archivo es demasiado grande para guardarse.");

            reservas.Add(await _presupuestoMemoria.ReservarAsync(FactorClaroYCifrado * restante + MargenCifradoBytes, cancellationToken));
            var exacto = new byte[restante];
            await contenido.ReadExactlyAsync(exacto, cancellationToken);

            // Un flujo que se puede posicionar dice su longitud de verdad; si aun así
            // trajera más, se sigue por el camino general en vez de truncar el documento.
            var sonda = new byte[1];
            if (await contenido.ReadAsync(sonda, cancellationToken) == 0)
                return exacto;

            using var resto = new MemoryStream();
            resto.Write(exacto);
            resto.Write(sonda);
            CryptographicOperations.ZeroMemory(exacto);
            return await LeerPorTrozosReservandoAsync(contenido, resto, reservas, cancellationToken);
        }

        using var memoria = new MemoryStream();
        return await LeerPorTrozosReservandoAsync(contenido, memoria, reservas, cancellationToken);
    }

    private async Task<byte[]> LeerPorTrozosReservandoAsync(
        Stream contenido, MemoryStream memoria, List<ReservaMemoriaDocumentos> reservas, CancellationToken cancellationToken)
    {
        long reservadoBufer = reservas.Sum(r => r.Bytes);
        var trozo = new byte[81920];
        int leidos;
        while ((leidos = await contenido.ReadAsync(trozo, cancellationToken)) > 0)
        {
            // El MemoryStream crece al doble: lo que se reserva sigue ese crecimiento.
            while (memoria.Length + leidos > reservadoBufer)
            {
                var ampliacion = Math.Max(TrozoReservaBytes, reservadoBufer);
                reservas.Add(await _presupuestoMemoria.ReservarAsync(ampliacion, cancellationToken));
                reservadoBufer += ampliacion;
            }

            memoria.Write(trozo, 0, leidos);
        }

        CryptographicOperations.ZeroMemory(trozo);
        // La copia del tamaño exacto convive un momento con el búfer del MemoryStream,
        // y después con el cifrado: las dos, en una sola reserva.
        reservas.Add(await _presupuestoMemoria.ReservarAsync(FactorClaroYCifrado * memoria.Length + MargenCifradoBytes, cancellationToken));
        var exacto = memoria.ToArray();
        if (memoria.TryGetBuffer(out var bufer))
            CryptographicOperations.ZeroMemory(bufer.AsSpan());
        return exacto;
    }

    private static void LiberarReservas(List<ReservaMemoriaDocumentos> reservas)
    {
        foreach (var reserva in reservas)
            reserva.Dispose();
        reservas.Clear();
    }

    public async Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
    {
        var rutaCompleta = ResolverRutaSegura(identificador);

        // Un identificador de otro tenant (o sin tenant resuelto) se
        // comporta exactamente igual que "no existe" — nunca se revela que
        // pertenece a otro tenant, mismo criterio que el fix IDOR del
        // Issue #18 para los Ids de entidades.
        //
        // El tenant se vuelve a leer aquí en vez de dentro del descifrado: sin
        // él no hay ruta que resolver, así que este es el único punto donde la
        // ausencia significa "no existe" y no un descifrado a ciegas.
        if (rutaCompleta is null || _tenantActual.TenantId is not { } tenantId || !ExisteEnVolumen(rutaCompleta))
            throw new FileNotFoundException("No encontramos el archivo solicitado.");

        return await AbrirReservandoAsync(rutaCompleta, identificador, tenantId, maximoBytes: null, cancellationToken);
    }

    /// <summary>
    /// <see cref="IFileStorageService.ExisteAsync"/>: la misma condición con la que <see cref="AbrirAsync"/> responde «no
    /// existe» (ruta segura del Tenant activo y fichero en disco), sin reservar memoria, leer ni descifrar.
    /// </summary>
    public Task<bool> ExisteAsync(string identificador, CancellationToken cancellationToken = default) =>
        Task.FromResult(ResolverRutaSegura(identificador) is { } rutaCompleta
            && _tenantActual.TenantId is not null && ExisteEnVolumen(rutaCompleta));

    private bool ExisteEnVolumen(string ruta)
    {
        ExigirVolumen();
        return File.Exists(ruta);
    }

    /// <summary>Lo que se espera al disco en <see cref="ConsultarDisponibilidadAsync"/>: quien pregunta tiene una transacción abierta.</summary>
    private static readonly TimeSpan PlazoConsulta = TimeSpan.FromSeconds(5);

    /// <summary>
    /// <see cref="IFileStorageService.ConsultarDisponibilidadAsync"/>. «No está» exige que la carpeta del Tenant sí esté: sin
    /// ella el volumen no está montado, porque todo archivo apuntado se escribió dentro.
    /// </summary>
    public async Task<DisponibilidadArchivo> ConsultarDisponibilidadAsync(string identificador, CancellationToken cancellationToken = default)
    {
        if (ResolverRutaSegura(identificador) is not { } ruta)
            return DisponibilidadArchivo.SinComprobar;

        try
        {
            // En otro hilo: un volumen de red caído deja colgada la llamada al sistema, que no se puede cancelar.
            return await Task.Run(() => ConsultarEnDisco(ruta), cancellationToken).WaitAsync(PlazoConsulta, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // Sin la clave: basta el tipo para saber si es el volumen, el permiso o el plazo.
            _logger.LogError("El almacén de archivos no ha podido decir si un archivo está ({Motivo}).", ex.GetType().Name);
            return DisponibilidadArchivo.SinComprobar;
        }
    }

    private DisponibilidadArchivo ConsultarEnDisco(string ruta)
    {
        ExigirVolumen();
        try
        {
            return File.GetAttributes(ruta).HasFlag(FileAttributes.Directory)
                ? DisponibilidadArchivo.SinComprobar : DisponibilidadArchivo.Disponible;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            ExigirVolumen();
            return Directory.Exists(Path.GetDirectoryName(ruta)) ? DisponibilidadArchivo.Ausente : DisponibilidadArchivo.SinComprobar;
        }
    }

    /// <summary>
    /// <see cref="IFileStorageService.AbrirHastaAsync"/>: el tamaño en disco (el cifrado, que nunca es menor que el claro
    /// salvo por el margen del formato) decide antes de reservar, leer o descifrar; tras descifrar, el claro se vuelve a
    /// medir contra el tope. Mismo «no existe» que <see cref="AbrirAsync"/> para otro Tenant.
    /// </summary>
    public async Task<Stream> AbrirHastaAsync(string identificador, long maximoBytes, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximoBytes);
        var rutaCompleta = ResolverRutaSegura(identificador);
        if (rutaCompleta is null || _tenantActual.TenantId is not { } tenantId || !ExisteEnVolumen(rutaCompleta))
            throw new FileNotFoundException("No encontramos el archivo solicitado.");

        return await AbrirReservandoAsync(rutaCompleta, identificador, tenantId, maximoBytes, cancellationToken);
    }

    /// <summary>
    /// La única lectura del almacenamiento que cruza Tenants. No es pública ni la implementa este tipo: la expone
    /// <see cref="LecturaDeDiscoDelTenantPropietario"/> como <see cref="IAlmacenArchivosDelTenantPropietario"/>, una
    /// instancia distinta, para que quien tenga este almacén por <see cref="IFileStorageService"/> no pueda alcanzarla con
    /// un cast, ni con <c>dynamic</c> desde fuera de Infrastructure (dentro, lo impide el barrido de identificadores de
    /// <c>AlmacenDeDiscoSoloPorSusPuertosTests</c>). Hoy solo la usa el adaptador de Inbound, que abre los originales del Tenant de la Empresa
    /// contratista y el PDF de la Información del Centro del Tenant TCE para el Tenant TEC (B-29) (ADR-013, K-3; hasta M2 era <c>AbrirOriginalAsync</c> de este mismo tipo, con el mismo cuerpo). La
    /// referencia tiene que empezar por la carpeta del Tenant indicado (<see cref="ClavesDeAlmacen.EsDeLaCarpetaDelTenant"/>,
    /// la misma regla a la que delega <c>OriginalesInbound.EsDelTenant</c>) y resolver dentro de ella (si no, «no existe»,
    /// igual que <see cref="AbrirAsync"/>), y se descifra con la clave derivada de ese Tenant, nunca con la del Tenant
    /// activo.
    /// </summary>
    internal async Task<Stream> AbrirDelTenantPropietarioAsync(
        string identificador, Guid tenantPropietarioId, CancellationToken cancellationToken = default, long? maximoBytes = null)
    {
        if (maximoBytes is { } limite)
            ArgumentOutOfRangeException.ThrowIfNegative(limite);
        if (tenantPropietarioId == Guid.Empty || identificador is null
            || !ClavesDeAlmacen.EsDeLaCarpetaDelTenant(identificador, tenantPropietarioId))
            throw new FileNotFoundException("No encontramos el archivo solicitado.", identificador);

        var rutaCompleta = ResolverRutaSegura(identificador, tenantPropietarioId);
        if (rutaCompleta is null)
            throw new FileNotFoundException("No encontramos el archivo solicitado.");

        // Sin File.Exists: responde «no» igual si falta el archivo, si falta la carpeta o si no hay permiso. La apertura los
        // distingue, y solo que falte el archivo es «no existe».
        try
        {
            ExigirVolumen();
            return await AbrirReservandoAsync(rutaCompleta, identificador, tenantPropietarioId, maximoBytes, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            throw new FileNotFoundException("No encontramos el archivo solicitado.");
        }
        catch (Exception error) when (error is DirectoryNotFoundException or UnauthorizedAccessException)
        {
            // Quien responde a una persona lo cuenta como «no existe»: aquí queda constancia de que es del almacén.
            _logger.LogError("El almacén no pudo abrir un archivo guardado. {Diagnostico}", DiagnosticoExcepcion.Describir(error));
            throw;
        }
    }

    /// <summary>
    /// Reserva el pico de la lectura (disco, copias del descifrado y claro: el mismo factor que el
    /// guardado) antes de abrir el fichero, para no retener su handle mientras espera hueco, y lo
    /// lee con la longitud medida antes de reservar: si el fichero cambiara entre medias, el
    /// descifrado falla cerrado. Tras descifrar, la reserva baja a lo que de verdad retiene el
    /// flujo mientras se sirve —el claro—, para que una descarga lenta no bloquee el pico entero.
    /// </summary>
    private async Task<Stream> AbrirReservandoAsync(
        string ruta, string identificador, Guid tenantId, long? maximoBytes, CancellationToken cancellationToken)
    {
        // Se mide abriéndolo, no con FileInfo: sin carpeta, FileInfo responde que no existe el archivo.
        long longitud;
        using (var medida = File.OpenHandle(ruta))
            longitud = RandomAccess.GetLength(medida);
        if (longitud > Array.MaxLength)
            throw new InvalidOperationException("El archivo es demasiado grande para abrirse.");
        if (longitud > maximoBytes + MargenCifradoBytes)
            throw new ArchivoAlmacenadoDemasiadoGrandeException();

        // Con tope, quien abre ya retiene reservas de otros archivos de la misma operación (Unir PDF): esperar hueco con
        // ellas retenidas haría que varias operaciones se esperasen entre sí hasta agotar el plazo. Sin tope, como siempre.
        var pico = FactorClaroYCifrado * longitud + MargenCifradoBytes;
        ReservaMemoriaDocumentos reserva;
        if (maximoBytes is null)
            reserva = await _presupuestoMemoria.ReservarAsync(pico, cancellationToken);
        else if (!_presupuestoMemoria.TryReservar(pico, out reserva))
            throw new PresupuestoMemoriaAgotadoException();

        try
        {
            var bytes = new byte[longitud];
            await using (var archivo = new FileStream(ruta, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous))
                await archivo.ReadExactlyAsync(bytes, cancellationToken);

            var claro = Descifrar(bytes, identificador, tenantId);
            if (claro.LongLength > maximoBytes)
                throw new ArchivoAlmacenadoDemasiadoGrandeException();
            // También documentos anteriores a la activación y originales leídos por el puerto Inbound.
            await ComprobarContenidoAsync(claro, cancellationToken);
            reserva.ReducirA(claro.LongLength + MargenCifradoBytes);
            return new FlujoConReserva(claro, reserva);
        }
        catch
        {
            reserva.Dispose();
            throw;
        }
    }

    /// <summary>
    /// El claro descifrado, de solo lectura, con la reserva que lo cubre: la devuelve al cerrarse,
    /// una sola vez aunque se cierre por <see cref="Stream.Dispose()"/> y por
    /// <see cref="Stream.DisposeAsync"/> (<see cref="ReservaMemoriaDocumentos.Dispose"/> es idempotente).
    /// El finalizador es solo la red: un llamador que olvidara cerrar el flujo dejaría el presupuesto
    /// del proceso mermado para siempre; cerrado, <see cref="Stream.Close"/> lo suprime.
    /// </summary>
    private sealed class FlujoConReserva(byte[] contenido, ReservaMemoriaDocumentos reserva) : MemoryStream(contenido, writable: false)
    {
        ~FlujoConReserva() => reserva.Dispose();

        protected override void Dispose(bool disposing)
        {
            try { base.Dispose(disposing); }
            finally { reserva.Dispose(); }
        }

        public override async ValueTask DisposeAsync()
        {
            try { await base.DisposeAsync(); }
            finally { reserva.Dispose(); }
        }
    }

    public async Task EliminarTrasPurgaAsync(string identificador, CancellationToken cancellationToken)
    {
        switch (await ConsultarDisponibilidadAsync(identificador, cancellationToken))
        {
            case DisponibilidadArchivo.Ausente:
                return;
            case DisponibilidadArchivo.Disponible:
                await EliminarAsync(identificador, cancellationToken);
                return;
            default:
                throw new IOException("No se pudo comprobar el archivo antes de la purga.");
        }
    }

    public async Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
    {
        var rutaCompleta = ResolverRutaSegura(identificador);

        // Misma resolución segura que al abrir: un identificador de otro
        // tenant no resuelve, así que la purga de un tenant nunca puede
        // borrar archivos de otro.
        if (rutaCompleta is null) return;

        // File.Exists también devuelve falso ante errores de acceso. Solo la ausencia
        // comprobada permite contabilizar el archivo como suprimido.
        cancellationToken.ThrowIfCancellationRequested();
        ExigirVolumen();
        File.Delete(rutaCompleta);
        if (await ConsultarDisponibilidadAsync(identificador, cancellationToken) != DisponibilidadArchivo.Ausente)
            throw new IOException("No se pudo confirmar la eliminación del archivo.");
    }

    /// <summary>
    /// Protector derivado del tenant: el identificador entra como propósito
    /// adicional, así que el material de clave de un tenant no sirve para
    /// descifrar los archivos de otro. El aislamiento deja de descansar solo
    /// en que la comprobación de ruta sea correcta.
    ///
    /// <b>Qué tenant, exactamente</b>: el de <see cref="ITenantActual"/>, que
    /// es el tenant <i>operado</i> — bajo un workspace delegado devuelve el
    /// seleccionado, no el de origen del usuario que sube el archivo. Es lo
    /// correcto aquí: el documento pertenece al tenant cuya documentación se
    /// está gestionando, no al del Gestor CAE externo que lo aporta. Queda
    /// escrito porque es una decisión, no una coincidencia: si alguna vez se
    /// cambiara <see cref="ITenantActual"/> para devolver el tenant de origen
    /// (que se pide con <c>ICurrentUserService.ObtenerTenantOrigenIdAsync</c>,
    /// y es otra cosa), todos los archivos escritos hasta entonces dejarían de
    /// descifrarse.
    ///
    /// Sin tenant resuelto no se escribe nada: <see cref="GuardarAsync"/> falla
    /// cerrado. Es deliberado — fuera de una petición HTTP (siembra, hosted
    /// services, trabajos de fondo) no hay tenant, y usar un propósito de
    /// relleno crearía un espacio criptográfico compartido por todos los
    /// tenants justo en el caso que nadie prueba.
    /// </summary>
    private IDataProtector ProtectorDeTenant(Guid tenantId) =>
        _dataProtectionProvider.CreateProtector("CaeManager.Archivos.v2", tenantId.ToString("N"));

    private byte[] Descifrar(byte[] bytesDisco, string identificador, Guid tenantId)
    {
        if (EmpiezaConMarcaV2(bytesDisco))
        {
            try
            {
                return ProtectorDeTenant(tenantId).Unprotect(bytesDisco[MarcaFormatoV2.Length..]);
            }
            catch (CryptographicException ex)
            {
                // Fallo CERRADO. La marca dice que esto se escribió cifrado,
                // así que un descifrado fallido no es un archivo antiguo: es
                // la clave equivocada, corrupción o manipulación. Servir los
                // bytes tal cual entregaría contenido no autenticado como si
                // fuera legítimo, que es exactamente lo que el cifrado existe
                // para impedir.
                _alertaOperativa.Emitir(
                    $"Un archivo cifrado del Tenant propietario {tenantId:N} no supera la verificación de integridad. " +
                    "Puede ser manipulación, corrupción o pérdida del material de claves de Data Protection; la huella está en el aviso del registro.",
                    NivelAlertaOperativa.Critica);
                _logger.LogWarning(
                    "Un archivo cifrado del Tenant propietario {TenantPropietarioId} no supera la verificación de integridad. Huella del archivo: {HuellaArchivo}.",
                    tenantId.ToString("N"), HuellaArchivo(identificador));

                throw new InvalidDataException(
                    "El archivo no supera la verificación de integridad y no se puede servir.", ex);
            }
        }

        // Sin marca: escrito antes del formato v2. Ver el comentario de clase.
        //
        // AMBAS salidas de aquí dejan constancia, y son dos poblaciones
        // distintas de archivo, no una:
        //
        //   · cifrado con el protector v1, sin marca — escrito entre el
        //     2a2c76dd (2026-08-01, cuando entró el cifrado en reposo) y el
        //     formato v2;
        //   · en claro, anterior al cifrado en reposo.
        //
        // Por la cronología, la segunda no debería existir en producción (el
        // primer despliegue real se fecha el 2026-08-24, posterior al cifrado
        // v1), pero eso no está comprobado sobre el volumen. La primera sí
        // puede haberla, y se servía en silencio, de modo que un registro sin
        // avisos se leía como "ya no queda nada legado" justo cuando quedaba
        // todo. Retirar la rama con esa lectura dejaría ilegible cada
        // documento subido antes del despliegue del formato v2. De ahí que se
        // registren las dos.
        try
        {
            var descifrado = _protectorLegado.Unprotect(bytesDisco);

            _logger.LogWarning(
                "Se sirvió un archivo legado cifrado con el protector v1 y sin marca de formato del Tenant propietario {TenantPropietarioId}. Huella del archivo: {HuellaArchivo}. " +
                "Mientras existan, la rama legada no se puede retirar: hacerlo dejaría este archivo ilegible.",
                tenantId.ToString("N"), HuellaArchivo(identificador));

            return descifrado;
        }
        catch (CryptographicException ex)
        {
            // Ni marca v2 ni payload v1 autenticado. Puede ser un legado en
            // claro, pero también un fichero escrito por quien tenga acceso al
            // volumen (ese contenido se entregaría como legítimo del Tenant
            // propietario) o un v1 cuya clave ya no está en el llavero (se
            // entregaría ciphertext como si fuera el documento). Las tres son
            // para mirarlas ya, no mañana: alerta crítica, como la rama v2.
            //
            // La alerta solo nombra al Tenant propietario: ni contenido ni
            // nombre de archivo, que en disco conserva la extensión que trajo
            // el original y esa puede ser personal. El mensaje es el mismo
            // para todos los archivos de un Tenant, así que una población
            // legada agrupa en una incidencia por Tenant en vez de abrir una
            // por archivo. El aviso del registro, a continuación, es el que
            // lleva la huella para localizarlo en el volumen.
            var mensajeAlerta =
                $"{(_rechazarLegadoEnClaro ? "Se rechazó" : "Se sirvió en claro")} un archivo sin cifrar ni marca de formato " +
                $"del Tenant propietario {tenantId:N}. Puede ser un legado en claro, manipulación del volumen de " +
                "almacenamiento o pérdida de la clave del protector v1; la huella está en el aviso del registro.";
            _alertaOperativa.Emitir(mensajeAlerta, NivelAlertaOperativa.Critica);

            if (_rechazarLegadoEnClaro)
            {
                _logger.LogWarning(
                    "Se rechazó un archivo sin cifrar ni marca de formato del Tenant propietario {TenantPropietarioId}. Huella del archivo: {HuellaArchivo}: " +
                    "AlmacenamientoArchivos:RechazarLegadoEnClaro está activo.",
                    tenantId.ToString("N"), HuellaArchivo(identificador));

                throw new InvalidDataException(
                    "El archivo no supera la verificación de integridad y no se puede servir.", ex);
            }

            _logger.LogWarning(
                "Se sirvió un archivo legado sin cifrar ni marca de formato del Tenant propietario {TenantPropietarioId}. Huella del archivo: {HuellaArchivo}. " +
                "Mientras existan, la rama legada no se puede retirar y un contenido manipulado no se distingue de uno antiguo.",
                tenantId.ToString("N"), HuellaArchivo(identificador));

            return bytesDisco;
        }
    }

    internal static string HuellaArchivo(string identificador) => HuellaArchivoAlmacenado.Calcular(identificador, out _);

    private static bool EmpiezaConMarcaV2(byte[] contenido) =>
        contenido.Length >= MarcaFormatoV2.Length
        && contenido.AsSpan(0, MarcaFormatoV2.Length).SequenceEqual(MarcaFormatoV2);

    private string? ResolverRutaSegura(string identificador) =>
        _tenantActual.TenantId is { } tenantId ? ResolverRutaSegura(identificador, tenantId) : null;

    private string? ResolverRutaSegura(string identificador, Guid tenantId)
    {
        var partes = identificador.Split('/', 2);
        if (partes.Length != 2) return null;

        // El identificador nunca debe permitir escapar del directorio base
        // (path traversal) — se sanea cada segmento por separado.
        var carpetaSolicitada = Path.GetFileName(partes[0]);
        var nombreArchivo = Path.GetFileName(partes[1]);

        if (!string.Equals(carpetaSolicitada, CarpetaDeTenant(tenantId), StringComparison.Ordinal))
            return null;

        return Path.Combine(_rutaBase, carpetaSolicitada, nombreArchivo);
    }

    private static string CarpetaDeTenant(Guid tenantId) => tenantId.ToString("N");
}
