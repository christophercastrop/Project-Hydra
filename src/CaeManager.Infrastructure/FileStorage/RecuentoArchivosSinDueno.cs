using System.Buffers;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Archivos;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Exportacion;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.FileStorage;

/// <summary>Opciones del recuento de archivos sin dueño (<c>Archivos:RecuentoSinDueno</c>). Apagado de serie.</summary>
public sealed class RecuentoArchivosSinDuenoOptions
{
    public const string SeccionConfiguracion = "Archivos:RecuentoSinDueno";
    public const int TamanoLoteMaximo = 1000;

    /// <summary>Con false el servicio de fondo no hace nada.</summary>
    public bool Activo { get; set; }

    /// <summary>Cada cuánto cuenta el líder. Un día por defecto; entre un minuto y siete días.</summary>
    public TimeSpan Intervalo { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Claves por consulta, entre 1 y <see cref="TamanoLoteMaximo"/>.</summary>
    public int TamanoLote { get; set; } = 200;
}

/// <summary>
/// Cuántos archivos apuntados hace más de <see cref="RecuentoArchivosSinDueno.Plazo"/> hay en cada caso. Solo números: ni
/// claves ni nombres.
/// </summary>
/// <param name="EnUso">Alguna fila del Tenant propietario lo referencia y el archivo está.</param>
/// <param name="EnUsoSinArchivo">Alguna fila lo referencia y el archivo no está: hay que mirarlo.</param>
/// <param name="SinDueno">Nadie lo referencia, tampoco la auditoría, y el archivo está.</param>
/// <param name="SoloApuntado">Nadie lo referencia y el archivo no está: la subida no llegó a escribirse o ya se quitó.</param>
/// <param name="VersionAnterior">
/// Ninguna fila lo referencia, el archivo está y es el que tenía un Documento antes de un cambio: se abre desde la auditoría,
/// así que no es un archivo sin dueño.
/// </param>
/// <param name="SoloEnAuditoria">
/// Ninguna fila lo referencia, el archivo está y la auditoría lo nombra de otra manera: consta, pero desde ella no se abre.
/// </param>
public readonly record struct ResultadoRecuentoArchivos(
    int EnUso, int EnUsoSinArchivo, int SinDueno, int SoloApuntado, int VersionAnterior, int SoloEnAuditoria)
{
    public int Total => EnUso + EnUsoSinArchivo + SinDueno + SoloApuntado + VersionAnterior + SoloEnAuditoria;
}

/// <summary>
/// Cuenta los archivos apuntados en <see cref="ArchivoPendienteDeReferencia"/> que nadie referencia (issue #2123). Solo lee:
/// ni borra archivos ni quita filas.
///
/// <para>
/// Un Tenant propietario por llamada, con su <see cref="AmbitoTenantExplicito"/> ya establecido: la RLS y la carpeta del
/// almacén lo exigen. Mira todas las columnas que guardan una clave (<see cref="CamposDelNucleo"/> y las que aporta cada
/// módulo), incluidas las filas dadas de baja, que se pueden restaurar. Lo que ninguna referencia se busca además en la
/// auditoría, que guarda la clave que tenía una fila antes de cambiarla.
/// </para>
/// </summary>
public sealed class RecuentoArchivosSinDueno
{
    /// <summary>Lo que se espera a que un formulario abierto guarde lo que ya subió.</summary>
    public static readonly TimeSpan Plazo = TimeSpan.FromHours(24);

    /// <summary>
    /// Las columnas del Núcleo que guardan una clave del almacén. Una columna nueva se añade aquí o en la contribución de su
    /// módulo: <c>ColumnasDeArchivoEnElRecuentoTests</c> falla si aparece una sin clasificar.
    /// </summary>
    internal static readonly IReadOnlyList<CampoReferenciaArchivo> CamposDelNucleo =
    [
        CampoReferenciaArchivo.De<Documento>(nameof(Documento.ArchivoUrl)),
        CampoReferenciaArchivo.De<TipoDocumentoCentro>(nameof(TipoDocumentoCentro.ArchivoUrl)),
        CampoReferenciaArchivo.De<PlantillaDocumentoVersion>(nameof(PlantillaDocumentoVersion.ArchivoOriginalUrl)),
        CampoReferenciaArchivo.De<FirmaGuardadaUsuario>(nameof(FirmaGuardadaUsuario.ImagenUrl)),
        CampoReferenciaArchivo.De<SelloEmpresa>(nameof(SelloEmpresa.ImagenUrl)),
        CampoReferenciaArchivo.De<SolicitudExportacionCompleta>(nameof(SolicitudExportacionCompleta.UbicacionFichero)),
        CampoReferenciaArchivo.DelTenant(nameof(Tenant.LogoArchivoClave))
    ];

    /// <summary>Registros de auditoría que se recorren por consulta. Acota la memoria y lo que tarda cada una.</summary>
    internal int RegistrosPorConsulta { get; init; } = 2000;

    /// <summary>
    /// Cuántos archivos que nadie referencia se guardan en memoria antes de buscarlos en la auditoría: unas decenas de
    /// MB. Con menos, que es lo normal, la auditoría del Tenant se recorre una sola vez.
    /// </summary>
    internal int TopeEnMemoria { get; init; } = 100_000;

    private readonly CaeManagerDbContext _db;
    private readonly IFileStorageService _almacen;
    private readonly int _tamanoLote;

    public RecuentoArchivosSinDueno(
        CaeManagerDbContext db, IFileStorageService almacen, IOptions<RecuentoArchivosSinDuenoOptions> opciones,
        IServiceProvider servicios)
    {
        _db = db;
        _almacen = almacen;
        _tamanoLote = Math.Clamp(opciones.Value.TamanoLote, 1, RecuentoArchivosSinDuenoOptions.TamanoLoteMaximo);
        Campos = CamposDelNucleo.Concat(CampoReferenciaArchivo.ParaRecuento(servicios)).ToList();
    }

    /// <summary>Las columnas que se miran, las del Núcleo y las de los módulos.</summary>
    internal IReadOnlyList<CampoReferenciaArchivo> Campos { get; }

    public async Task<ResultadoRecuentoArchivos> ContarAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        // Con otro ámbito, la RLS y el almacén mirarían otro Tenant y todo parecería suelto.
        if (tenantId == Guid.Empty || AmbitoTenantExplicito.TenantIdActual != tenantId)
            throw new InvalidOperationException("El recuento de archivos sin dueño exige el ámbito de su Tenant propietario.");

        var resultado = new ResultadoRecuentoArchivos();
        var sinReferencia = new HashSet<string>(StringComparer.Ordinal);
        string? ultima = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var claves = await PaginaDeClaves(_db, tenantId, ultima, _tamanoLote).ToListAsync(cancellationToken);
            if (claves.Count == 0)
                break;

            // Las filas se leen antes que los usos: lo guardado entre las dos lecturas se ve como en uso.
            var enUso = new HashSet<string>(StringComparer.Ordinal);
            foreach (var campo in Campos)
                enUso.UnionWith(await campo.ConsultaEnUso(_db, tenantId, claves).ToListAsync(cancellationToken));

            foreach (var clave in claves)
            {
                // Sin poder mirar el almacén no hay cifras: ExisteAsync diría que no está ninguno, y saldrían cero sin dueño.
                var disponibilidad = await _almacen.ConsultarDisponibilidadAsync(clave, cancellationToken);
                if (disponibilidad == DisponibilidadArchivo.SinComprobar)
                    throw new IOException("El almacén de archivos no responde: el recuento no se da por hecho.");

                var existe = disponibilidad == DisponibilidadArchivo.Disponible;
                if (enUso.Contains(clave))
                    resultado = existe
                        ? resultado with { EnUso = resultado.EnUso + 1 }
                        : resultado with { EnUsoSinArchivo = resultado.EnUsoSinArchivo + 1 };
                else if (existe)
                    sinReferencia.Add(clave);
                else
                    resultado = resultado with { SoloApuntado = resultado.SoloApuntado + 1 };
            }

            if (sinReferencia.Count >= TopeEnMemoria)
            {
                resultado = await RepartirSinReferenciaAsync(resultado, tenantId, sinReferencia, cancellationToken);
                sinReferencia.Clear();
            }

            if (claves.Count < _tamanoLote)
                break;
            ultima = claves[^1];
        }

        return await RepartirSinReferenciaAsync(resultado, tenantId, sinReferencia, cancellationToken);
    }

    /// <summary>
    /// Recorre la auditoría del Tenant y reparte lo que ninguna fila referencia: versión anterior de un Documento, solo
    /// nombrado en la auditoría, o sin dueño. Si alguna consulta falla no devuelve nada: a medias, daría por sin dueño lo que
    /// quedara por mirar.
    /// </summary>
    private async Task<ResultadoRecuentoArchivos> RepartirSinReferenciaAsync(
        ResultadoRecuentoArchivos resultado, Guid tenantId, HashSet<string> sinReferencia, CancellationToken cancellationToken)
    {
        if (sinReferencia.Count == 0)
            return resultado;

        var carpeta = $"{tenantId:N}/";
        var nombres = sinReferencia.Select(NombreDe).ToHashSet(StringComparer.Ordinal);
        var tamano = Math.Max(1, RegistrosPorConsulta);
        var versionesAnteriores = new HashSet<string>(StringComparer.Ordinal);
        var nombradas = new HashSet<string>(StringComparer.Ordinal);
        (DateTime FechaUtc, Guid Id)? ultimo = null;
        while (true)
        {
            var registros = await PaginaDeAuditoria(_db, tenantId, carpeta, ultimo, tamano).ToListAsync(cancellationToken);
            foreach (var registro in registros)
            {
                AnotarNombradas(registro.DatosAntes, carpeta, nombres, registro.EsDeDocumento ? versionesAnteriores : nombradas);
                AnotarNombradas(registro.DatosDespues, carpeta, nombres, nombradas);
            }

            if (registros.Count < tamano)
                break;
            ultimo = (registros[^1].FechaUtc, registros[^1].Id);
        }

        foreach (var clave in sinReferencia)
        {
            var nombre = NombreDe(clave);
            resultado = versionesAnteriores.Contains(nombre) ? resultado with { VersionAnterior = resultado.VersionAnterior + 1 }
                : nombradas.Contains(nombre) ? resultado with { SoloEnAuditoria = resultado.SoloEnAuditoria + 1 }
                : resultado with { SinDueno = resultado.SinDueno + 1 };
        }

        return resultado;
    }

    /// <summary>
    /// Anota los archivos buscados que aparecen en <paramref name="json"/> detrás de la carpeta de su Tenant, en cualquier
    /// propiedad. Compara sin extensión: el nombre lo genera el almacén, no se repite y el JSON no lo escapa.
    /// </summary>
    internal static void AnotarNombradas(string? json, string carpeta, HashSet<string> buscados, HashSet<string> encontrados)
    {
        if (json is null)
            return;

        var porNombre = buscados.GetAlternateLookup<ReadOnlySpan<char>>();
        var resto = json.AsSpan();
        for (var i = resto.IndexOf(carpeta, StringComparison.Ordinal); i >= 0; i = resto.IndexOf(carpeta, StringComparison.Ordinal))
        {
            resto = resto[(i + carpeta.Length)..];
            if (porNombre.TryGetValue(NombreSinExtension(resto), out var nombre))
                encontrados.Add(nombre);
        }
    }

    /// <summary>El nombre es un <c>Guid</c>: acaba en lo primero que no pueda formar parte de él, sea la extensión o el texto que siga.</summary>
    private static readonly SearchValues<char> CaracteresDelNombre =
        SearchValues.Create("0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ-");

    private static string NombreDe(string clave) => NombreSinExtension(clave.AsSpan(clave.LastIndexOf('/') + 1)).ToString();

    private static ReadOnlySpan<char> NombreSinExtension(ReadOnlySpan<char> desdeElNombre)
    {
        var fin = desdeElNombre.IndexOfAnyExcept(CaracteresDelNombre);
        return fin < 0 ? desdeElNombre : desdeElNombre[..fin];
    }

    /// <summary>
    /// La página de claves apuntadas hace más de <see cref="Plazo"/>, detrás de <paramref name="ultima"/>. EF traduce
    /// <c>DateTime.UtcNow</c> al <c>now()</c> de PostgreSQL, el mismo reloj que puso la hora al apuntar.
    /// </summary>
    internal static IQueryable<string> PaginaDeClaves(CaeManagerDbContext db, Guid tenantId, string? ultima, int tamano) =>
        db.Set<ArchivoPendienteDeReferencia>().AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.GuardadoEnUtc < DateTime.UtcNow - Plazo
                && (ultima == null || string.Compare(p.Clave, ultima) > 0))
            .OrderBy(p => p.Clave)
            .Select(p => p.Clave)
            .Take(tamano);

    /// <summary>
    /// La página de registros de auditoría del Tenant detrás de <paramref name="ultimo"/>, por fecha, que es como los ordena su
    /// índice. Ningún índice busca dentro del JSON, así que se recorren todos, pero el contenido solo viaja si nombra la
    /// carpeta. Pagina por registros recorridos y no por encontrados: así ninguna consulta recorre la auditoría entera.
    /// </summary>
    internal static IQueryable<RegistroRecorrido> PaginaDeAuditoria(
        CaeManagerDbContext db, Guid tenantId, string carpeta, (DateTime FechaUtc, Guid Id)? ultimo, int tamano)
    {
        var registros = db.Set<RegistroAuditoria>().AsNoTracking().Where(r => r.TenantId == tenantId);
        if (ultimo is var (fecha, id))
            // La fecha sola no cambia el resultado: es lo que PostgreSQL sabe usar para saltarse los meses ya recorridos.
            registros = registros.Where(r => r.FechaUtc >= fecha
                && EF.Functions.GreaterThan(ValueTuple.Create(r.FechaUtc, r.Id), ValueTuple.Create(fecha, id)));
        return registros
            .OrderBy(r => r.FechaUtc).ThenBy(r => r.Id)
            .Take(tamano)
            .Select(r => new RegistroRecorrido(
                r.FechaUtc, r.Id, r.EntidadTipo == nameof(Documento),
                r.DatosAntes != null && r.DatosAntes.Contains(carpeta) ? r.DatosAntes : null,
                r.DatosDespues != null && r.DatosDespues.Contains(carpeta) ? r.DatosDespues : null));
    }

    internal sealed record RegistroRecorrido(DateTime FechaUtc, Guid Id, bool EsDeDocumento, string? DatosAntes, string? DatosDespues);
}
