using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.EstadoMaterializado;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.EstadoMaterializado;

/// <summary>Una fracción por ámbito efectivo. El recuento de Trabajador sirve para distinguir la falta de documentos.</summary>
public sealed record MedicionExigible(FraccionCumplimiento Total, int ParesTrabajador);

/// <summary>
/// Un grupo de pares exigidos de <c>EstadosRequisito</c> agregado en SQL por Centro y estado en TALVEG,
/// con lo que hace falta para decidir si la tabla sirve (<see cref="Vencidas"/>, <see cref="DeOtraVersion"/>).
/// </summary>
/// <param name="Cantidad">Pares del grupo.</param>
/// <param name="Vencidas">Pares cuya <c>ProximoCambioEl</c> ya llegó: el estado guardado es de un día anterior.</param>
/// <param name="DeOtraVersion">Pares calculados con una versión de la regla que no es la vigente.</param>
public sealed record GrupoDeParesExigidos(
    Guid CentroId, EstadoTalvegRequisito Estado, int Cantidad, int Vencidas, int DeOtraVersion);

/// <summary>
/// Lo que el Cuadro de dirección y el Dashboard ejecutivo leen de las tablas del estado materializado (PR 10 del plan). Solo
/// el cumplimiento, que las tablas guardan igual que el cálculo de hoy; nada que sea facturación ni tarifas.
///
/// <para>
/// Cada Tenant se decide por separado: el lector corre dentro del <c>AmbitoTenantExplicito</c> del Tenant que mira quien
/// llama, con el filtro global y la RLS de ese Tenant, y no mezcla datos de otro. Lo que no devuelve, se calcula como siempre.
/// </para>
/// </summary>
public interface ILectorCumplimientoDeDireccion
{
    /// <summary>
    /// El cumplimiento de esos Centros leído de <c>EstadosEntidad</c> (el mismo <c>FraccionCumplimiento</c> que
    /// <c>ICalculoEstadoCentroService.CalcularCumplimientoAsync</c>), con las guardas de <see cref="ILectorEstadoCentros"/>:
    /// Tenant completo y fila fiable. Los Centros que no salen en el resultado se calculan.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CumplimientoDeCentrosAsync(
        IReadOnlyCollection<Guid> centroIds, CancellationToken cancellationToken);

    /// <summary>
    /// El cumplimiento de esos Centros sumando pares (Inicio, Visión de cartera y la columna por Tenant beneficiario del
    /// Cuadro de dirección), leído de <c>EstadosRequisito</c>: todos los pares de Trabajador y Empresa exigibles, incluso heredados.
    /// <c>null</c> si la tabla no puede decidirlo y hay que calcular.
    /// </summary>
    /// <param name="centroIds">Los Centros visibles, incluso sin Asignaciones activas.</param>
    Task<MedicionExigible?> CumplimientoExigidoAsync(IReadOnlySet<Guid> centroIds, CancellationToken cancellationToken);
}

/// <summary>El lector que nunca lee: todo se calcula. Para los contenedores que no registran las tablas del estado.</summary>
public sealed class SinLectorDeCumplimientoDeDireccion : ILectorCumplimientoDeDireccion
{
    public static SinLectorDeCumplimientoDeDireccion Instancia { get; } = new();

    private SinLectorDeCumplimientoDeDireccion()
    {
    }

    public Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CumplimientoDeCentrosAsync(
        IReadOnlyCollection<Guid> centroIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<Guid, FraccionCumplimiento>>(new Dictionary<Guid, FraccionCumplimiento>());

    public Task<MedicionExigible?> CumplimientoExigidoAsync(
        IReadOnlySet<Guid> centroIds, CancellationToken cancellationToken) =>
        Task.FromResult<MedicionExigible?>(null);
}

/// <inheritdoc cref="ILectorCumplimientoDeDireccion"/>
public sealed class LectorCumplimientoDeDireccion(
    IEstadoMaterializadoQueryContext tablas,
    ILectorEstadoCentros lectorCentros,
    IAlcanceDatosService alcanceDatos,
    ITrabajadoresQueryContext trabajadoresContext,
    IDocumentosQueryContext documentosContext,
    ICalculoEstadoCentroService calculoCentro)
    : ILectorCumplimientoDeDireccion
{
    public async Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CumplimientoDeCentrosAsync(
        IReadOnlyCollection<Guid> centroIds, CancellationToken cancellationToken)
    {
        // El lector de Centros ya exige el Tenant completo y la fila fiable, y no devuelve nada si no se cumple.
        var leidos = await lectorCentros.LeerAsync(centroIds, cancellationToken);
        return leidos.ToDictionary(l => l.Key, l => l.Value.Cumplimiento);
    }

    public async Task<MedicionExigible?> CumplimientoExigidoAsync(
        IReadOnlySet<Guid> centros, CancellationToken cancellationToken)
    {
        if (centros.Count == 0)
            return null;

        // Con cartera parcial Inicio debe calcular sobre sus Centros visibles, sin usar el agregado del Tenant propietario.
        if (!await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken))
            return null;

        var trabajadores = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var empresas = await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        var centroIds = centros.ToHashSet();
        var hoy = DiaDeNegocio.Hoy();
        const int versionDeLaRegla = CalculoEstadoMaterializado.VersionDeLaRegla;

        // En una sentencia, con el filtro del Tenant propietario y la RLS. La fila de versión, la cola vacía y la
        // cobertura de Centros se comprueban en la misma lectura que los pares y las posibles renuncias.
        // Hay una única fila de versión por Tenant propietario. La cobertura se comprueba una vez por versión.
        var versiones = tablas.VersionesEstadoTenant.Where(v => !tablas.RecalculosPendientes.Any()
            && tablas.EstadosEntidad.Count(e => e.Ambito == AmbitoEstadoEntidad.Centro && centroIds.Contains(e.EntidadId)) == centroIds.Count);
        var pares = from p in tablas.EstadosRequisito
                    join v in versiones on p.TenantId equals v.TenantId
                    join t in trabajadoresContext.Trabajadores on p.TitularId equals t.Id into personas
                    from t in personas.DefaultIfEmpty()
                    where centroIds.Contains(p.CentroId)
                        && ((p.AmbitoTitular == AmbitoAplicacion.Empresa && (empresas == null || empresas.Contains(p.TitularId)))
                            || (p.AmbitoTitular == AmbitoAplicacion.Trabajador && t != null
                                && (trabajadores == null || trabajadores.Contains(p.TitularId))))
                    select p;
        var filas = await (
            from p in pares
            join centro in tablas.EstadosEntidad.Where(e => e.Ambito == AmbitoEstadoEntidad.Centro)
                on p.CentroId equals centro.EntidadId
            join d in documentosContext.Documentos.Operativos() on p.DocumentoEfectivoId equals (Guid?)d.Id into documentos
            from d in documentos.DefaultIfEmpty()
            group p by new
            {
                p.CentroId,
                p.EstadoTalveg,
                p.AmbitoTitular,
                Renuncia = d != null && d.EsRenuncia,
                // Solo se desglosan los posibles pendientes. La peor acreditación del par no identifica
                // el pendiente del documento efectivo si hay varios canales.
                Candidato = centro.PendientesEnPlataforma > 0 && p.BloqueaAcceso ? p.DocumentoEfectivoId : null
            } into g
            select new
            {
                g.Key.CentroId,
                g.Key.EstadoTalveg,
                g.Key.Renuncia,
                g.Key.AmbitoTitular,
                g.Key.Candidato,
                Cantidad = g.Count(),
                Vencidas = g.Count(x => x.ProximoCambioEl != null && x.ProximoCambioEl <= hoy),
                DeOtraVersion = g.Count(x => x.VersionCalculo != versionDeLaRegla),
            }).ToListAsync(cancellationToken);

        var grupos = filas.GroupBy(f => (f.CentroId, f.EstadoTalveg))
            .Select(g => new GrupoDeParesExigidos(g.Key.CentroId, g.Key.EstadoTalveg, g.Sum(f => f.Cantidad),
                g.Sum(f => f.Vencidas), g.Sum(f => f.DeOtraVersion)))
            .ToList();
        // Sin pares guardados, una tabla incompleta y un ámbito sin exigencias son indistinguibles.
        if (grupos.Count == 0)
            return null;

        var candidatos = filas.Where(f => f.Candidato.HasValue).Select(f => f.CentroId).Distinct().ToList();
        var pendientes = candidatos.Count == 0
            ? new HashSet<(Guid, Guid)>()
            : (await calculoCentro.PendientesEnLaPlataformaAsync(candidatos, hoy, cancellationToken))
                .Where(p => p.BloqueaAcceso).Select(p => (p.CentroId, p.DocumentoId)).ToHashSet();
        var excluidos = filas.Where(f => f.Renuncia || (f.Candidato is { } id && pendientes.Contains((f.CentroId, id))))
            .Select(f => new GrupoDeParesExigidos(f.CentroId, f.EstadoTalveg, f.Cantidad, 0, 0))
            .ToList();

        var total = Sumar(grupos, excluidos, centros);
        return total is null ? null : new MedicionExigible(total,
            filas.Where(f => f.AmbitoTitular == AmbitoAplicacion.Trabajador).Sum(f => f.Cantidad));
    }

    /// <summary>
    /// La fracción de los grupos de los Centros dados, con la misma regla de «al día» que el cálculo
    /// (<see cref="CumplimientoDocumental.EsConforme(EstadoDocumento, bool)"/>): todo par entra en el denominador y solo el que
    /// vale sin renuncia ni pendiente bloqueante, en el numerador. Pura. <c>null</c> si algún grupo no se puede dar por bueno: una frontera ya
    /// llegada, otra versión de la regla o un estado que no es el de un documento.
    /// </summary>
    public static FraccionCumplimiento? Sumar(
        IReadOnlyCollection<GrupoDeParesExigidos> grupos,
        IReadOnlyCollection<GrupoDeParesExigidos> excluidos,
        IReadOnlySet<Guid> centros)
    {
        var excluidosPorGrupo = excluidos
            .GroupBy(r => (r.CentroId, r.Estado))
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Cantidad));

        var alDia = 0;
        var requeridos = 0;
        foreach (var grupo in grupos.Where(g => centros.Contains(g.CentroId)))
        {
            if (grupo.Vencidas > 0 || grupo.DeOtraVersion > 0 || grupo.Estado.ComoEstadoDocumento() is not { } estado)
                return null;

            var excluidosDelGrupo = Math.Min(grupo.Cantidad, excluidosPorGrupo.GetValueOrDefault((grupo.CentroId, grupo.Estado)));
            requeridos += grupo.Cantidad;
            if (CumplimientoDocumental.EsConforme(estado, esRenuncia: false))
                alDia += grupo.Cantidad - excluidosDelGrupo;
        }

        return new FraccionCumplimiento(alDia, requeridos);
    }
}
