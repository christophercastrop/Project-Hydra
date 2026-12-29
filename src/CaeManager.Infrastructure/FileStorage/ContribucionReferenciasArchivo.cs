using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Infrastructure.FileStorage;

/// <summary>
/// Puerto de contribución del Núcleo (ADR-013, mecanismo 10): cada módulo aporta los campos de sus entidades que guardan
/// una clave del almacenamiento de archivos, y los barridos transversales del Núcleo (hoy,
/// <see cref="ReparacionAdjuntosTemporales"/> y <see cref="RecuentoArchivosSinDueno"/>) los recorren sin nombrar las entidades del módulo. Lo registra el módulo
/// en el punto de composición, junto con su nombre en <see cref="ModulosConReferenciasArchivo"/>: un módulo declarado
/// que no aporta hace fallar el barrido antes de tocar nada, en vez de dejar sus claves sin recorrer.
/// </summary>
public interface IContribucionReferenciasArchivo
{
    /// <summary>El módulo que aporta, con el nombre que declara <see cref="ModulosConReferenciasArchivo"/>.</summary>
    string Modulo { get; }

    IReadOnlyList<CampoReferenciaArchivo> Campos { get; }
}

/// <summary>
/// Los módulos que, según la composición, tienen que aportar sus campos a los barridos del Núcleo. Se registra una sola
/// vez: sin declaración, con más de una, con una vacía o con un módulo declarado sin contribución, ningún barrido se
/// ejecuta (falla cerrada).
/// </summary>
public sealed record ModulosConReferenciasArchivo(IReadOnlyCollection<string> Modulos)
{
    /// <summary>
    /// Las contribuciones de todos los módulos registradas en <paramref name="servicios"/>, o una excepción si falta o se
    /// repite alguna. <paramref name="consecuencia"/> cierra el mensaje: qué deja de hacerse.
    /// </summary>
    internal static IReadOnlyList<IContribucionReferenciasArchivo> ExigirContribuciones(
        IServiceProvider servicios, string consecuencia)
    {
        // Todas las declaraciones, no la última: con GetService, un segundo registro taparía al primero.
        var declaraciones = servicios.GetServices<ModulosConReferenciasArchivo>().ToList();
        if (declaraciones.Count == 0)
            throw new InvalidOperationException(
                $"La composición no declara qué módulos aportan referencias de archivo: {consecuencia}.");
        if (declaraciones.Count > 1)
            throw new InvalidOperationException(
                $"La composición declara más de una vez qué módulos aportan referencias de archivo: {consecuencia}.");
        var declarados = declaraciones[0];
        if (declarados.Modulos.Count == 0)
            throw new InvalidOperationException(
                $"La composición declara vacía la lista de módulos que aportan referencias de archivo: {consecuencia}.");
        var contribuciones = servicios.GetServices<IContribucionReferenciasArchivo>().ToList();
        // Un módulo que aporta dos veces es un error de composición (el barrido recorrería sus campos dos veces): falla
        // cerrada, como la declaración repetida (deuda baja de la revisión de la #2247).
        var repetidos = contribuciones.GroupBy(c => c.Modulo, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (repetidos.Count > 0)
            throw new InvalidOperationException(
                $"Las referencias de archivo de {string.Join(", ", repetidos)} se aportan más de una vez: {consecuencia}.");
        var faltan = declarados.Modulos.Except(contribuciones.Select(c => c.Modulo), StringComparer.Ordinal).ToList();
        if (faltan.Count > 0)
            throw new InvalidOperationException(
                $"Faltan las referencias de archivo de {string.Join(", ", faltan)}: {consecuencia}.");
        return contribuciones;
    }
}

/// <summary>
/// Un campo de texto de una entidad de EF que guarda una clave del almacenamiento. Se construye con <see cref="De{T}"/>
/// para que cada barrido lea el tipo concreto sin reflexión.
/// </summary>
public sealed class CampoReferenciaArchivo
{
    private CampoReferenciaArchivo(Type entidad, string campo,
        Func<ReparacionAdjuntosTemporales, List<PropertyEntry>, CancellationToken, Task> recoger,
        Func<CaeManagerDbContext, Guid, IReadOnlyCollection<string>, IQueryable<string>> consultaEnUso,
        Func<CaeManagerDbContext, Guid, IQueryable<string>> referencias)
    {
        Entidad = entidad;
        Campo = campo;
        Recoger = recoger;
        ConsultaEnUso = consultaEnUso;
        Referencias = referencias;
    }

    private Func<CaeManagerDbContext, Guid, IQueryable<string>> Referencias { get; }

    /// <summary>Comprueba también los alias que el almacén resuelve al mismo nombre de archivo.</summary>
    internal Task<bool> UsaArchivoAsync(CaeManagerDbContext db, Guid tenantId, string clave, CancellationToken ct)
    {
        var sufijo = "/" + Path.GetFileName(clave.Replace('\\', '/')).ToLowerInvariant();
        return Referencias(db, tenantId).AnyAsync(r => r == clave ||
            r.Replace("\\", "/").ToLower().EndsWith(sufijo), ct);
    }

    public Type Entidad { get; }

    public string Campo { get; }

    internal Func<ReparacionAdjuntosTemporales, List<PropertyEntry>, CancellationToken, Task> Recoger { get; }

    /// <summary>De las claves dadas, las que alguna fila del Tenant propietario guarda en este campo, también dada de baja.</summary>
    internal Func<CaeManagerDbContext, Guid, IReadOnlyCollection<string>, IQueryable<string>> ConsultaEnUso { get; }

    /// <summary>El guardado toma los campos registrados aunque no haya una declaración de módulos.</summary>
    internal static IEnumerable<CampoReferenciaArchivo> ParaGuardado(IServiceProvider servicios) =>
        servicios.GetServices<IContribucionReferenciasArchivo>().SelectMany(c => c.Campos);

    /// <summary>El recuento exige la declaración completa para no dar por suelto un archivo en uso.</summary>
    internal static IEnumerable<CampoReferenciaArchivo> ParaRecuento(IServiceProvider servicios) =>
        ModulosConReferenciasArchivo.ExigirContribuciones(servicios,
                "el recuento no se ejecuta, porque daría por sueltos archivos que esas referencias usan")
            .SelectMany(c => c.Campos);

    // La consulta de exportación incluye la papelera y repone siempre el Tenant propietario.
    public static CampoReferenciaArchivo De<T>(string campo) where T : EntidadConTenant =>
        Crear<T>(campo, (db, tenantId) => ExportacionCompletaTenant.ConsultaDeTenant<T>(db, tenantId));

    // El logotipo está en el propio Tenant, que no hereda de EntidadConTenant.
    internal static CampoReferenciaArchivo DelTenant(string campo) =>
        Crear<Tenant>(campo, (db, tenantId) => db.Tenants.AsNoTracking().Where(t => t.Id == tenantId));

    private static CampoReferenciaArchivo Crear<T>(string campo, Func<CaeManagerDbContext, Guid, IQueryable<T>> filas)
        where T : class =>
        new(typeof(T), campo, (reparacion, referencias, ct) => reparacion.RecogerAsync<T>(campo, referencias, ct),
            (db, tenantId, claves) => filas(db, tenantId)
                .Where(e => claves.Contains(EF.Property<string>(e, campo)))
                .Select(e => EF.Property<string>(e, campo))
                .Distinct(),
            (db, tenantId) => filas(db, tenantId).Select(e => EF.Property<string>(e, campo)));
}
