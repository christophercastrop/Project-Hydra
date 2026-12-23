using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Tenants;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Infrastructure.FileStorage;

public sealed record AdjuntoTemporalDefinitivo(string RutaAnterior, string RutaNueva, bool ExisteEnDisco)
{
    /// <summary>
    /// <c>false</c> cuando ni los metadatos ni el nombre en disco conservan la extensión original:
    /// el definitivo queda sin extensión, igual que lo dejaría hoy <c>GuardarAsync</c>.
    /// </summary>
    public bool ExtensionRecuperada { get; init; } = true;

    /// <summary>
    /// <c>true</c> cuando ya existe un fichero con el nombre definitivo. Si el origen falta o tiene
    /// el mismo contenido, es una reparación interrumpida y solo se actualiza la referencia,
    /// salvo que sin el origen el destino pueda ser de otro archivo (<see cref="NoSeModifica"/>);
    /// si el contenido difiere, aplicar se detiene sin sobrescribir nada.
    /// </summary>
    public bool DestinoOcupado { get; init; }

    /// <summary><c>true</c> cuando la referencia se deja como está, también al aplicar: no hay archivo, o el del destino puede ser de otro.</summary>
    public bool NoSeModifica { get; init; }
}

/// <summary>
/// Mantenimiento administrativo explícito, con el contexto de bootstrap y la aplicación detenida.
/// No modifica RLS. Solo considera referencias persistidas; nunca enumera ni elimina huérfanos.
/// Disco y PostgreSQL no comparten transacción: ante un error se compensan los renombrados.
/// Tras una interrupción basta con relanzarlo: un destino que ya guarda el contenido se reanuda
/// actualizando solo la referencia. Una referencia sin fichero en disco se informa y no se toca.
/// Nunca inventa una extensión: si no puede recuperarse, el definitivo queda sin ella y se
/// registra un aviso con el tipo y el id de cada registro afectado, sin nombres de fichero.
/// Recorre los campos que nombra aquí y los que cada módulo aporta por
/// <see cref="IContribucionReferenciasArchivo"/> (ADR-013, mecanismo 10). Fuera de los tests solo se construye con
/// <see cref="Crear"/>, que toma del contenedor todas las contribuciones registradas: así ningún llamador puede dejar
/// fuera las de un módulo.
/// </summary>
public sealed class ReparacionAdjuntosTemporales
{
    private readonly DbContext db;
    private readonly ILogger _logger;

    internal ReparacionAdjuntosTemporales(
        DbContext db, IEnumerable<IContribucionReferenciasArchivo> contribuciones, ILogger? logger = null)
    {
        this.db = db;
        CamposAportados = contribuciones.SelectMany(c => c.Campos).ToList();
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// La reparación con las contribuciones de todos los módulos registradas en <paramref name="servicios"/>. Falla cerrada
    /// si la composición no declara <see cref="ModulosConReferenciasArchivo"/> exactamente una vez y no vacía, si un módulo
    /// aporta más de una contribución, o si a un módulo declarado le falta la suya: con <c>--aplicar</c> se renombraría un archivo que también referencia un campo no recogido, y esa
    /// referencia quedaría rota.
    /// </summary>
    public static ReparacionAdjuntosTemporales Crear(IServiceProvider servicios, DbContext db, ILogger? logger = null)
    {
        // Todas las declaraciones, no la última: con GetService, un segundo registro taparía al primero.
        var declaraciones = servicios.GetServices<ModulosConReferenciasArchivo>().ToList();
        if (declaraciones.Count == 0)
            throw new InvalidOperationException(
                "La composición no declara qué módulos aportan referencias de archivo: la reparación no se ejecuta.");
        if (declaraciones.Count > 1)
            throw new InvalidOperationException(
                "La composición declara más de una vez qué módulos aportan referencias de archivo: la reparación no se ejecuta.");
        var declarados = declaraciones[0];
        if (declarados.Modulos.Count == 0)
            throw new InvalidOperationException(
                "La composición declara vacía la lista de módulos que aportan referencias de archivo: la reparación no se ejecuta.");
        var contribuciones = servicios.GetServices<IContribucionReferenciasArchivo>().ToList();
        // Un módulo que aporta dos veces es un error de composición (el barrido recorrería sus campos dos veces): falla
        // cerrada, como la declaración repetida (deuda baja de la revisión de la #2247).
        var repetidos = contribuciones.GroupBy(c => c.Modulo, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (repetidos.Count > 0)
            throw new InvalidOperationException(
                $"Las referencias de archivo de {string.Join(", ", repetidos)} se aportan más de una vez: la reparación no se ejecuta.");
        var faltan = declarados.Modulos.Except(contribuciones.Select(c => c.Modulo), StringComparer.Ordinal).ToList();
        if (faltan.Count > 0)
            throw new InvalidOperationException(
                $"Faltan las referencias de archivo de {string.Join(", ", faltan)}: la reparación no se ejecuta, porque " +
                "podría renombrar archivos que esas referencias comparten.");
        return new(db, contribuciones, logger);
    }

    /// <summary>Los campos que aportan los módulos, en el orden en que se recogen.</summary>
    internal IReadOnlyList<CampoReferenciaArchivo> CamposAportados { get; }

    public const string Argumento = "--reparar-adjuntos-temporales";
    private static readonly Regex Sufijo = new(@"\.tmp-[0-9a-f]{32}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool Aplicar(string[] argumentos)
    {
        if (argumentos.Contains("--aplicar") && argumentos.Contains("--simular"))
            throw new ArgumentException("--simular y --aplicar son incompatibles.");
        return argumentos.Contains("--aplicar");
    }

    public async Task<IReadOnlyList<AdjuntoTemporalDefinitivo>> EjecutarAsync(
        string raiz, bool aplicar = false, CancellationToken cancellationToken = default)
    {
        raiz = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raiz));
        if (!Directory.Exists(raiz))
            throw new DirectoryNotFoundException(raiz);
        if (aplicar && db.Database.CreateExecutionStrategy().RetriesOnFailure)
            throw new InvalidOperationException("El mantenimiento de ficheros exige un contexto sin reintentos automáticos.");
        // Sin DeleteOnClose: este mantenimiento nunca borra ningún fichero.
        using var bloqueo = aplicar
            ? new FileStream(Path.Combine(raiz, ".reparar-adjuntos-temporales.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
            : null;
        await using var transaccion = aplicar ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var referencias = await RecogerTodasAsync(cancellationToken);

        var resultado = new List<AdjuntoTemporalDefinitivo>();
        var movidos = new List<(string Origen, string Destino)>();
        var cambiadas = new List<(PropertyEntry Propiedad, string Anterior)>();
        var confirmacionIniciada = false;
        try
        {
            var planes = Planificar(referencias);
            var ajenos = await DestinosQuePuedenSerAjenosAsync(raiz, planes, cancellationToken);
            foreach (var (grupo, anterior, nuevaPrevista, rutaEntera, conExtensionPrevista) in planes)
            {
                var nueva = nuevaPrevista;
                var origen = Resolver(raiz, anterior);
                var existeOrigen = File.Exists(origen);
                var existeCorto = File.Exists(Resolver(raiz, nueva));
                var existeEntero = rutaEntera is not null && File.Exists(Resolver(raiz, rutaEntera));
                // Una reparación anterior a LongitudMaximaExtension pudo renombrarlo con la extensión entera y quedar sin
                // confirmar: el archivo se deja donde está y la referencia pasa a apuntarle. Solo se mira el destino que
                // aquella calculaba; otro archivo parecido puede ser ajeno.
                if (!existeOrigen && !existeCorto && existeEntero) nueva = rutaEntera!;
                var destino = Resolver(raiz, nueva);
                var existeDestino = File.Exists(destino);
                var conExtension = conExtensionPrevista || nueva == rutaEntera;
                // Sin el origen no hay contenido con el que comprobar que el archivo del destino es el suyo, y apuntar a uno
                // ajeno enseñaría el documento de otro.
                var destinoDudoso = !existeOrigen && existeDestino && ((existeCorto && existeEntero) || ajenos.Contains(nueva));
                var sinArchivo = !existeOrigen && !existeDestino;
                resultado.Add(new(anterior, nueva, existeOrigen)
                {
                    ExtensionRecuperada = conExtension,
                    DestinoOcupado = existeDestino,
                    NoSeModifica = sinArchivo || destinoDudoso,
                });
                if (!conExtension)
                    Avisar(grupo, "Adjunto definitivo sin extensión original recuperable: {Entidad} {Id}. Se deja sin extensión.");
                if (sinArchivo)
                {
                    // Sin fichero que renombrar: la referencia no se toca y el resto sigue.
                    Avisar(grupo, "Adjunto definitivo sin fichero en disco: {Entidad} {Id}. No se modifica la referencia.");
                    continue;
                }
                if (destinoDudoso)
                {
                    Avisar(grupo, "Adjunto definitivo con un destino que puede ser de otro archivo: {Entidad} {Id}. No se modifica la referencia.");
                    continue;
                }
                if (!aplicar) continue;

                // Reanudación: el destino ya guarda el contenido (renombrado previo sin UPDATE
                // confirmado). Solo se actualiza la referencia; el origen, si queda, no se borra.
                var reanudacion = existeDestino && (!existeOrigen || MismoContenido(origen, destino));
                if (!reanudacion)
                {
                    // Move sin sobrescritura: una colisión con otro contenido falla antes del UPDATE.
                    File.Move(origen, destino);
                    movidos.Add((origen, destino));
                }
                foreach (var delTenant in grupo.GroupBy(p => TenantPropietario(p.EntityEntry)))
                {
                    using var ambito = AmbitoTenantExplicito.Establecer(delTenant.Key);
                    foreach (var propiedad in delTenant)
                    {
                        cambiadas.Add((propiedad, anterior));
                        propiedad.CurrentValue = nueva;
                    }
                    await db.SaveChangesAsync(cancellationToken);
                }
            }
            if (aplicar)
            {
                confirmacionIniciada = true;
                await transaccion!.CommitAsync(cancellationToken);
            }
            return resultado;
        }
        catch (Exception fallo)
        {
            var errores = new List<Exception> { fallo };
            foreach (var (origen, destino) in movidos.AsEnumerable().Reverse())
            {
                try
                {
                    // Si COMMIT devolvió un error, su resultado puede ser incierto.
                    // Ambas rutas conservan el contenido: ninguna posible referencia queda rota.
                    if (confirmacionIniciada) File.Copy(destino, origen, overwrite: false);
                    else File.Move(destino, origen);
                }
                catch (Exception compensacion) { errores.Add(compensacion); }
            }
            foreach (var (propiedad, anterior) in cambiadas)
            {
                propiedad.CurrentValue = anterior;
                propiedad.IsModified = false;
            }
            if (errores.Count > 1)
                throw new AggregateException("Reparación fallida; revisar los renombrados cuya compensación falló. No se ha borrado ningún fichero.", errores);
            if (confirmacionIniciada)
                throw new InvalidOperationException("Confirmación de base de datos incierta: se conservan ambas rutas. Revisar las referencias antes de reintentar.", fallo);
            throw;
        }
    }

    private async Task<List<PropertyEntry>> RecogerTodasAsync(CancellationToken cancellationToken)
    {
        var referencias = new List<PropertyEntry>();
        await RecogerAsync<Documento>("ArchivoUrl", referencias, cancellationToken);
        await RecogerAsync<AdjuntoMensaje>("ArchivoUrl", referencias, cancellationToken);
        await RecogerAsync<TipoDocumentoCentro>("ArchivoUrl", referencias, cancellationToken);
        // Los campos aportados se recogen donde se recogía la evidencia Inbound antes de ADR-013 M2 (K-17): el orden de
        // recogida fija el del informe, que así no cambia.
        foreach (var campo in CamposAportados)
            await campo.Recoger(this, referencias, cancellationToken);
        await RecogerAsync<PlantillaDocumentoVersion>("ArchivoOriginalUrl", referencias, cancellationToken);
        await RecogerAsync<SolicitudCertificacionTgss>("EvidenciaArchivoRuta", referencias, cancellationToken);
        await RecogerAsync<VerificacionExternaSubcontrata>("EvidenciaArchivoRuta", referencias, cancellationToken);
        await RecogerAsync<FirmaGuardadaUsuario>("ImagenUrl", referencias, cancellationToken);
        await RecogerAsync<SelloEmpresa>("ImagenUrl", referencias, cancellationToken);
        await RecogerAsync<Tenant>("LogoArchivoClave", referencias, cancellationToken);
        return referencias;
    }

    private sealed record Plan(IGrouping<string, PropertyEntry> Grupo, string Anterior, string Nueva, string? RutaEntera, bool ConExtension);

    /// <summary>A dónde va cada archivo temporal. No mira el disco.</summary>
    private static List<Plan> Planificar(List<PropertyEntry> referencias)
    {
        var planes = new List<Plan>();
        foreach (var grupo in referencias.GroupBy(p => (string)p.CurrentValue!, StringComparer.Ordinal))
        {
            // También las referencias eliminadas o sustituidas: la papelera puede restaurarlas
            // y su blob debe entrar en la copia de seguridad igual que el de una vigente.
            var anterior = grupo.Key;
            if (!Sufijo.IsMatch(anterior)) continue;
            // Se comparan enteras, también las que no se guardan por largas: dos distintas discrepan igual, y una sola manda
            // sobre la de la referencia aunque el archivo acabe sin extensión.
            var extensionesOriginales = grupo.Select(p => NombreOriginal(p.EntityEntry)).OfType<string>()
                .Select(NombreArchivoDefinitivo.ExtensionCompleta)
                .Where(e => e.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            if (extensionesOriginales.Length > 1)
                throw new InvalidOperationException($"Las referencias a {anterior} discrepan sobre la extensión original.");
            var declarada = extensionesOriginales.SingleOrDefault() ?? NombreArchivoDefinitivo.ExtensionCompleta(anterior);
            var carpeta = anterior[..^Path.GetFileName(anterior).Length];
            var sinExtension = Path.GetFileNameWithoutExtension(NombreArchivoDefinitivo.SinSufijosTemporales(Path.GetFileName(anterior)));
            var seGuarda = declarada.Length is > 0 and <= NombreArchivoDefinitivo.LongitudMaximaExtension;
            // Al quitar una extensión larga puede quedar al final otro sufijo temporal, y la copia de seguridad los excluye.
            var nueva = carpeta + (seGuarda ? sinExtension + declarada : NombreArchivoDefinitivo.SinSufijosTemporales(sinExtension));
            planes.Add(new(grupo, anterior, nueva, seGuarda || declarada.Length == 0 ? null : carpeta + sinExtension + declarada, seGuarda));
        }
        return planes;
    }

    /// <summary>
    /// Los destinos que otro archivo también reclama: el de otro temporal de esta ejecución, o uno al que ya apunta una referencia
    /// reparada. Una reparación confirma todas las referencias de un archivo a la vez, así que esa otra no es de este.
    /// </summary>
    private async Task<HashSet<string>> DestinosQuePuedenSerAjenosAsync(string raiz, List<Plan> planes, CancellationToken cancellationToken)
    {
        var ajenos = planes.SelectMany(p => p.RutaEntera is null ? [p.Nueva] : new[] { p.Nueva, p.RutaEntera })
            .GroupBy(r => r, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sinOrigen = planes.Where(p => !File.Exists(Resolver(raiz, p.Anterior)))
            .SelectMany(p => p.RutaEntera is null ? [p.Nueva] : new[] { p.Nueva, p.RutaEntera })
            .Where(r => File.Exists(Resolver(raiz, r))).Distinct(StringComparer.Ordinal).ToArray();
        if (sinOrigen.Length == 0) return ajenos;

        _rutasBuscadas = sinOrigen;
        try
        {
            ajenos.UnionWith((await RecogerTodasAsync(cancellationToken)).Select(p => (string)p.CurrentValue!));
        }
        finally
        {
            _rutasBuscadas = null;
        }
        return ajenos;
    }

    /// <summary>Con valor, <see cref="RecogerAsync{T}"/> busca estas rutas exactas en vez de los temporales.</summary>
    private string[]? _rutasBuscadas;

    internal async Task RecogerAsync<T>(string campo, List<PropertyEntry> referencias, CancellationToken ct) where T : class
    {
        if (db.Model.FindEntityType(typeof(T)) is null) return;
        // Solo este comando administrativo usa el contexto de bootstrap; los filtros
        // de la aplicación no deben ocultar referencias de otros Tenants propietarios.
        var todas = db.Set<T>().IgnoreQueryFilters();
        var buscadas = _rutasBuscadas;
        var filas = await (buscadas is null
                ? todas.Where(e => EF.Property<string>(e, campo) != null && EF.Property<string>(e, campo).ToLower().Contains(".tmp-"))
                : todas.Where(e => buscadas.Contains(EF.Property<string>(e, campo))))
            .ToListAsync(ct);
        referencias.AddRange(filas.Select(e => db.Entry(e).Property(campo)));
    }

    private static string? NombreOriginal(EntityEntry entidad)
    {
        foreach (var campo in new[] { "NombreArchivoOriginal", "NombreArchivo", "EvidenciaNombreArchivo" })
            if (entidad.Metadata.FindProperty(campo) is not null && entidad.Property(campo).CurrentValue is string nombre)
                return nombre;
        return null;
    }

    // El Tenant es su propio Tenant propietario; cualquier otra entidad debe declarar TenantId.
    // Sin él no se fija ningún ámbito inventado: la reparación se detiene antes de escribir.
    private static Guid TenantPropietario(EntityEntry entidad) =>
        entidad.Entity is Tenant tenant ? tenant.Id
        : entidad.Metadata.FindProperty("TenantId") is not null && entidad.Property("TenantId").CurrentValue is Guid id && id != Guid.Empty
            ? id
            : throw new InvalidOperationException($"{entidad.Metadata.ClrType.Name} no declara Tenant propietario.");

    // Solo tipo e id: nunca nombres de fichero ni rutas, que pueden contener datos personales.
    private void Avisar(IEnumerable<PropertyEntry> grupo, string plantilla)
    {
        foreach (var propiedad in grupo)
            _logger.LogWarning(plantilla,
                propiedad.EntityEntry.Metadata.ClrType.Name, propiedad.EntityEntry.Property("Id").CurrentValue);
    }

    private static bool MismoContenido(string a, string b)
    {
        using var primero = File.OpenRead(a);
        using var segundo = File.OpenRead(b);
        if (primero.Length != segundo.Length) return false;
        var bufferA = new byte[81920];
        var bufferB = new byte[81920];
        int leidos;
        while ((leidos = primero.ReadAtLeast(bufferA, bufferA.Length, throwOnEndOfStream: false)) > 0)
        {
            segundo.ReadExactly(bufferB, 0, leidos);
            if (!bufferA.AsSpan(0, leidos).SequenceEqual(bufferB.AsSpan(0, leidos))) return false;
        }
        return true;
    }

    private static readonly StringComparison ComparacionRutas =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Resolver(string raiz, string identificador)
    {
        var ruta = Path.GetFullPath(Path.Combine(raiz, identificador));
        if (!ruta.StartsWith(Path.TrimEndingDirectorySeparator(raiz) + Path.DirectorySeparatorChar,
                ComparacionRutas))
            throw new InvalidOperationException("La referencia sale del directorio raíz del almacén.");
        // Del fichero hacia arriba hasta la raíz, que fija la configuración: ningún tramo
        // bajo ella puede ser un enlace que saque el renombrado fuera del almacén.
        FileSystemInfo? actual = new FileInfo(ruta);
        while (actual is not null
            && !string.Equals(Path.TrimEndingDirectorySeparator(actual.FullName), raiz, ComparacionRutas))
        {
            if (actual.Exists && (actual.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("No se reparan referencias a través de enlaces simbólicos.");
            actual = actual is FileInfo fichero ? fichero.Directory : ((DirectoryInfo)actual).Parent;
        }
        return ruta;
    }
}
