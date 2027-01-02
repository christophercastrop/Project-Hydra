using CaeManager.Domain.Common;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Proyectos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Subcontratas;

/// <summary>
/// Una incidencia documental de un Trabajador de la Subcontrata — a
/// diferencia de <c>CausaEstadoCentro</c> no lleva ámbito: Documento no tiene
/// propietario Subcontrata (ver Project-Hydra-Negocio/tecnico/DOMAIN.md, propietario polimórfico
/// excluyente), así que toda causa aquí es siempre de un Trabajador.
/// </summary>
public record IncidenciaSubcontrataDto(
    string Descripcion, EstadoDocumento Estado, Guid? DocumentoId, Guid? TipoDocumentoId, DateOnly? FechaVencimiento,
    Guid? TrabajadorId = null);

/// <summary>Desglose de las incidencias de una Subcontrata por estado — mismo criterio que <c>RecuentosCentroDto</c>: no lleva contadores propios, se derivan de las listas.</summary>
public record RecuentosSubcontrataDto(
    IReadOnlyList<IncidenciaSubcontrataDto> Vencidas,
    IReadOnlyList<IncidenciaSubcontrataDto> Proximas)
{
    public static readonly RecuentosSubcontrataDto Vacio = new([], []);

    /// <summary>
    /// Documentos exigidos cuya vigencia nadie ha confirmado. No son incidencia de color (no tiñen la fila
    /// ni entran en <see cref="Vencidas"/> o <see cref="Proximas"/>), pero deciden el estado documental de la
    /// Subcontrata cuando no hay nada peor y se dicen en el motivo del listado.
    /// </summary>
    public IReadOnlyList<IncidenciaSubcontrataDto> SinConfirmar { get; init; } = [];

    public int TotalVencidas => Vencidas.Count;
    public int TotalProximas => Proximas.Count;
    public int TotalSinConfirmar => SinConfirmar.Count;

    /// <summary>
    /// El peor de las incidencias de sus Trabajadores. «Faltante» viaja en <see cref="Vencidas"/> y se lee como
    /// Vencido (mismo criterio que el desglose del listado). Sin nada pendiente es <see cref="EstadoDocumento.Vigente"/>,
    /// también cuando ningún Centro exige nada. <b>No es el estado de la Subcontrata</b>: ese es el de su documentación de
    /// Empresa (decisión D-1, <c>SubcontrataListaDto.EstadoDocumental</c>); esto resume a sus Trabajadores.
    /// </summary>
    public EstadoDocumento PeorEstado =>
        TotalVencidas > 0 ? EstadoDocumento.Vencido
        : Proximas.Any(p => p.Estado == EstadoDocumento.Urgente) ? EstadoDocumento.Urgente
        : TotalProximas > 0 ? EstadoDocumento.Proximo
        : TotalSinConfirmar > 0 ? EstadoDocumento.SinConfirmar
        : EstadoDocumento.Vigente;
}

/// <summary>Lo que el listado necesita de una Subcontrata, calculado en una sola pasada.</summary>
public record ResumenEstadoSubcontrata(
    FraccionCumplimiento Fraccion,
    IReadOnlyList<IncidenciaSubcontrataDto> Incidencias,
    IReadOnlyList<IncidenciaSubcontrataDto> SinConfirmar);

/// <summary>
/// Cálculo de cumplimiento documental de una Subcontrata ("Subcontrata 360",
/// mismo patrón que <see cref="ICalculoEstadoCentroService"/> para Centro
/// 360): agrega los Documentos de los Trabajadores de la Subcontrata frente a
/// lo que exige CADA Centro donde tienen una Asignación activa — un
/// Trabajador con más de un Centro activo cuenta un TipoDocumento como
/// exigido si lo exige cualquiera de ellos (el Documento es del Trabajador,
/// no del Centro, así que un único hecho de cumplimiento vale para todos).
/// Suma además los requisitos de cada Proyecto de tipo Evento futuro o vigente
/// al que esté asignado el Trabajador, tenga o no Asignación al Centro del
/// evento (decisión 2026-10-16, mismo criterio que el Centro), y no cuenta a
/// los voluntarios inactivos (sin evento vigente ni futuro).
/// Sin Documentos de "Empresa" ni <c>BloqueaAcceso</c>: este servicio resume a
/// los Trabajadores (porcentaje e incidencias del desplegable). El estado de la
/// Subcontrata, que sí es el de su documentación de Empresa con los requisitos
/// obligatorios de Centro (decisión D-1), no sale de aquí: lo pone
/// <c>ObtenerSubcontratasQueryHandler</c>.
/// </summary>
public interface ICalculoEstadoSubcontrataService
{
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<IncidenciaSubcontrataDto>>> CalcularAsync(
        IReadOnlyList<Guid> subcontrataIds, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CalcularCumplimientoAsync(
        IReadOnlyList<Guid> subcontrataIds, CancellationToken cancellationToken);

    /// <summary>
    /// Cumplimiento, incidencias y documentos sin confirmar de cada Subcontrata, con el mismo alcance y las
    /// mismas reglas que los otros dos métodos, en una sola pasada por los datos.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, ResumenEstadoSubcontrata>> CalcularResumenAsync(
        IReadOnlyList<Guid> subcontrataIds, CancellationToken cancellationToken);

    /// <summary>
    /// Los de esos Trabajadores que no son voluntarios inactivos (sin evento vigente ni futuro), como subconsulta: un voluntario
    /// inactivo no genera avisos por requisitos (mismo criterio que el listado de Trabajadores y que este resumen). Lo usa el
    /// listado de Subcontratas para contar sus Trabajadores bloqueados (decisión D-1) sin leer Proyectos por su cuenta.
    /// </summary>
    IQueryable<Guid> SinVoluntariosInactivos(IReadOnlyList<Guid> trabajadorIds);
}

public class CalculoEstadoSubcontrataService(
    ITrabajadoresQueryContext trabajadoresContext,
    IAsignacionesQueryContext asignacionesContext,
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IConfiguracionQueryContext configuracionContext,
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    IProyectosQueryContext proyectosContext,
    IRequisitosEventoQueryContext requisitosEventoContext)
    : ICalculoEstadoSubcontrataService
{
    public IQueryable<Guid> SinVoluntariosInactivos(IReadOnlyList<Guid> trabajadorIds)
    {
        var inactivos = ActividadVoluntarios.VoluntariosInactivosIds(trabajadoresContext.Trabajadores, proyectosContext, DiaDeNegocio.Hoy());
        return trabajadoresContext.Trabajadores
            .Where(t => trabajadorIds.Contains(t.Id) && !inactivos.Contains(t.Id))
            .Select(t => t.Id);
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<IncidenciaSubcontrataDto>>> CalcularAsync(
        IReadOnlyList<Guid> subcontrataIds, CancellationToken cancellationToken)
    {
        var (_, causasPorSubcontrata, _) = await CalcularBaseAsync(subcontrataIds, cancellationToken);
        return causasPorSubcontrata.ToDictionary(p => p.Key, p => (IReadOnlyList<IncidenciaSubcontrataDto>)p.Value);
    }

    public async Task<IReadOnlyDictionary<Guid, FraccionCumplimiento>> CalcularCumplimientoAsync(
        IReadOnlyList<Guid> subcontrataIds, CancellationToken cancellationToken)
    {
        var (fraccionPorSubcontrata, _, _) = await CalcularBaseAsync(subcontrataIds, cancellationToken);
        return fraccionPorSubcontrata.ToDictionary(p => p.Key, p => new FraccionCumplimiento(p.Value.AlDia, p.Value.Requeridos));
    }

    public async Task<IReadOnlyDictionary<Guid, ResumenEstadoSubcontrata>> CalcularResumenAsync(
        IReadOnlyList<Guid> subcontrataIds, CancellationToken cancellationToken)
    {
        var (fraccionPorSubcontrata, causasPorSubcontrata, sinConfirmarPorSubcontrata) = await CalcularBaseAsync(subcontrataIds, cancellationToken);
        return fraccionPorSubcontrata.ToDictionary(
            p => p.Key,
            p => new ResumenEstadoSubcontrata(
                new FraccionCumplimiento(p.Value.AlDia, p.Value.Requeridos),
                causasPorSubcontrata[p.Key],
                sinConfirmarPorSubcontrata[p.Key]));
    }

    private async Task<(
        Dictionary<Guid, (int AlDia, int Requeridos)> Fraccion,
        Dictionary<Guid, List<IncidenciaSubcontrataDto>> Causas,
        Dictionary<Guid, List<IncidenciaSubcontrataDto>> SinConfirmar)> CalcularBaseAsync(
        IReadOnlyList<Guid> subcontrataIds, CancellationToken cancellationToken)
    {
        var fraccionPorSubcontrata = subcontrataIds.Distinct().ToDictionary(id => id, _ => (AlDia: 0, Requeridos: 0));
        var causasPorSubcontrata = subcontrataIds.Distinct().ToDictionary(id => id, _ => new List<IncidenciaSubcontrataDto>());
        var sinConfirmarPorSubcontrata = subcontrataIds.Distinct().ToDictionary(id => id, _ => new List<IncidenciaSubcontrataDto>());

        if (subcontrataIds.Count == 0)
            return (fraccionPorSubcontrata, causasPorSubcontrata, sinConfirmarPorSubcontrata);

        var consultaTrabajadores = trabajadoresContext.Trabajadores
            .Where(t => t.SubcontrataId != null && subcontrataIds.Contains(t.SubcontrataId!.Value));

        // Mismo criterio que ObtenerTrabajadoresQuery: la Subcontrata visible
        // no implica que todos sus Trabajadores lo sean para la cartera del
        // usuario actual.
        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        if (trabajadorIdsVisibles is not null)
            consultaTrabajadores = consultaTrabajadores.Where(t => trabajadorIdsVisibles.Contains(t.Id));

        var hoy = DiaDeNegocio.Hoy();

        // Un voluntario inactivo, sin evento vigente ni futuro, no cuenta: mismo criterio que el estado del Centro y los avisos.
        var voluntariosInactivos = ActividadVoluntarios.VoluntariosInactivosIds(trabajadoresContext.Trabajadores, proyectosContext, hoy);
        consultaTrabajadores = consultaTrabajadores.Where(t => !voluntariosInactivos.Contains(t.Id));

        var trabajadores = await consultaTrabajadores
            .Select(t => new { t.Id, SubcontrataId = t.SubcontrataId!.Value, Nombre = t.Nombre + " " + t.Apellidos, t.TipoContratacion })
            .ToListAsync(cancellationToken);

        if (trabajadores.Count == 0)
            return (fraccionPorSubcontrata, causasPorSubcontrata, sinConfirmarPorSubcontrata);

        var subcontrataPorTrabajador = trabajadores.ToDictionary(t => t.Id, t => t.SubcontrataId);
        var nombrePorTrabajador = trabajadores.ToDictionary(t => t.Id, t => t.Nombre);
        var tipoContratacionPorTrabajador = trabajadores.ToDictionary(t => t.Id, t => t.TipoContratacion);
        var trabajadorIds = trabajadores.Select(t => t.Id).ToList();

        var asignacionesActivas = await asignacionesContext.Asignaciones
            .Where(a => a.FechaBaja == null && trabajadorIds.Contains(a.TrabajadorId))
            .Select(a => new { a.TrabajadorId, a.CentroId })
            .ToListAsync(cancellationToken);

        // Lo que pide cada evento futuro o vigente a quien está asignado a él, también al Trabajador de una Subcontrata
        // (decisión 2026-10-16, mismo criterio que CalculoEstadoCentroService): cuenta aunque no tenga Asignación al
        // Centro del evento y aunque ese Centro no incluya el tipo.
        var requisitosDeEvento = await RequisitosDeEventos
            .DeEventosQueLosAportan(
                trabajadoresContext.Trabajadores, proyectosContext, requisitosEventoContext.ProyectosRequisitos, tiposDocumentoContext.TiposDocumento, hoy)
            .Where(r => trabajadorIds.Contains(r.TrabajadorId))
            .Select(r => new { r.TrabajadorId, r.CentroId, r.TipoDocumentoId })
            .Distinct()
            .ToListAsync(cancellationToken);

        if (asignacionesActivas.Count == 0 && requisitosDeEvento.Count == 0)
            return (fraccionPorSubcontrata, causasPorSubcontrata, sinConfirmarPorSubcontrata);

        var centrosPorTrabajador = asignacionesActivas
            .GroupBy(a => a.TrabajadorId)
            .ToDictionary(g => g.Key, g => g.Select(a => a.CentroId).Distinct().ToList());

        // P1-X2: un Centro sin gestión CAE no exige ningún tipo a quien trabaja allí, tampoco por sus eventos.
        var sinGestionCae = await CentrosSinGestionCae.FiltrarAsync(
            centrosContext, asignacionesActivas.Select(a => a.CentroId).Concat(requisitosDeEvento.Select(r => r.CentroId)), cancellationToken);

        var tiposDeEventoPorTrabajador = requisitosDeEvento
            .Where(r => !sinGestionCae.Contains(r.CentroId))
            .GroupBy(r => r.TrabajadorId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.TipoDocumentoId).ToHashSet());

        var centroIds = asignacionesActivas.Select(a => a.CentroId).Distinct().ToList();

        var tiposCandidatos = await tiposDocumentoContext.TiposDocumento
            .Where(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador)
            .Select(t => new { t.Id, t.Nombre, CuentaParaCumplimiento = t.Requerido == RequisitoDocumental.Si, t.TiposContratacionDeSerie })
            .ToListAsync(cancellationToken);

        if (tiposCandidatos.Count == 0)
            return (fraccionPorSubcontrata, causasPorSubcontrata, sinConfirmarPorSubcontrata);

        var tipoIdsCandidatos = tiposCandidatos.Select(t => t.Id).ToHashSet();
        var nombrePorTipo = tiposCandidatos.ToDictionary(t => t.Id, t => t.Nombre);

        var filasPorPar = (await tiposDocumentoContext.TiposDocumentoCentros.AsNoTracking()
            .Where(tc => tipoIdsCandidatos.Contains(tc.TipoDocumentoId) && centroIds.Contains(tc.CentroId))
            .ToListAsync(cancellationToken))
            .ToDictionary(tc => (tc.TipoDocumentoId, tc.CentroId));

        // Unión por trabajador: un tipo cuenta como exigido si lo exige
        // cualquiera de sus centros activos — el Documento es suyo, no del
        // Centro, así que un solo hecho de cumplimiento cubre a todos.
        var tiposRequeridosPorTrabajador = new Dictionary<Guid, List<Guid>>();
        foreach (var trabajadorId in trabajadorIds)
        {
            var centrosDelTrabajador = centrosPorTrabajador.GetValueOrDefault(trabajadorId, []);
            var tiposDeEvento = tiposDeEventoPorTrabajador.GetValueOrDefault(trabajadorId);
            var tipoContratacion = tipoContratacionPorTrabajador[trabajadorId];

            tiposRequeridosPorTrabajador[trabajadorId] = tiposCandidatos
                .Where(t => tiposDeEvento?.Contains(t.Id) == true
                    || centrosDelTrabajador.Any(centroId => !sinGestionCae.Contains(centroId) && ResolucionTipoDocumentoCentro.Aplica(
                        filasPorPar, t.Id, centroId, t.CuentaParaCumplimiento, t.TiposContratacionDeSerie, tipoContratacion)))
                .Select(t => t.Id)
                .ToList();
        }

        var tipoIdsRequeridosGlobal = tiposRequeridosPorTrabajador.Values.SelectMany(t => t).Distinct().ToList();
        if (tipoIdsRequeridosGlobal.Count == 0)
            return (fraccionPorSubcontrata, causasPorSubcontrata, sinConfirmarPorSubcontrata);

        var documentosExistentes = await documentosContext.Documentos.Operativos()
            .Where(d => d.TrabajadorId != null
                && trabajadorIds.Contains(d.TrabajadorId!.Value)
                && tipoIdsRequeridosGlobal.Contains(d.TipoDocumentoId))
            .Select(d => new { d.Id, TrabajadorId = d.TrabajadorId!.Value, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento, d.FechaEmision, d.CreadoEnUtc, d.EsRenuncia })
            .ToListAsync(cancellationToken);

        var parametros = await configuracionContext.LeerVigenciaAsync(tiposDocumentoContext, cancellationToken);

        // Un documento operativo por par en el caso normal; con duplicados sin resolver manda el efectivo.
        var documentosPorPar = DocumentoEfectivo.UnoPorClave(
            documentosExistentes, d => (d.TrabajadorId, d.TipoDocumentoId), d => d.EstadoVigencia, d => d.FechaVencimiento, d => d.FechaEmision, d => d.CreadoEnUtc, d => d.Id, d => d.EsRenuncia, hoy);

        foreach (var trabajadorId in trabajadorIds)
        {
            var subcontrataId = subcontrataPorTrabajador[trabajadorId];
            var actual = fraccionPorSubcontrata[subcontrataId];

            foreach (var tipoId in tiposRequeridosPorTrabajador[trabajadorId])
            {
                var tieneDocumento = documentosPorPar.TryGetValue((trabajadorId, tipoId), out var documento);
                var estado = tieneDocumento
                    ? CalculadoraEstadoDocumento.Calcular(documento!.EstadoVigencia, documento.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, parametros.Tolerancia(tipoId))
                    : EstadoDocumento.Faltante;

                var alDia = actual.AlDia + (CumplimientoDocumental.EsConforme(estado, tieneDocumento && documento!.EsRenuncia) ? 1 : 0);
                actual = (alDia, actual.Requeridos + 1);

                // Sin vigencia confirmada no cuenta como al día en el porcentaje (no suma arriba) pero
                // tampoco es incidencia de color: mismo criterio que el Centro
                // (CalculoEstadoCentroService.AgregarCausasDeEmpresaAsync). Próximo y Urgente suman al día
                // y siguen siendo incidencia: son dos preguntas distintas.
                // Lo sin confirmar se apunta aparte: decide el estado documental del listado cuando no hay
                // nada peor, sin pasar a ser incidencia para quien lee solo las causas.
                if (estado is EstadoDocumento.SinCaducidad or EstadoDocumento.Vigente or EstadoDocumento.EnToleranciaMensual) continue;

                var incidencia = new IncidenciaSubcontrataDto(
                    $"{nombrePorTipo[tipoId]} — {nombrePorTrabajador[trabajadorId]}", estado,
                    tieneDocumento ? documento!.Id : null, tipoId, tieneDocumento ? documento!.FechaVencimiento : null, trabajadorId);
                (estado is EstadoDocumento.SinConfirmar ? sinConfirmarPorSubcontrata : causasPorSubcontrata)[subcontrataId].Add(incidencia);
            }

            fraccionPorSubcontrata[subcontrataId] = actual;
        }

        return (fraccionPorSubcontrata, causasPorSubcontrata, sinConfirmarPorSubcontrata);
    }
}
