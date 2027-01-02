using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Alertas;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.EstadoMaterializado;
using CaeManager.Application.Proyectos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Dashboard.Queries;

[AreaDelEncargo("Dashboard")]
public record ObtenerKpisDashboardQuery : IRequest<KpisDashboardDto>
{
    // Solo controla la proyección del anillo. La tasa siempre mide todos los requisitos visibles.
    public bool IncluirExigiblesDeInicio { get; init; }
}

public record KpisDashboardDto(
    int TrabajadoresActivos,
    int Centros,
    int DocumentosVencidos,
    int DocumentosUrgentes,
    int DocumentosProximos,
    int DocumentosVigentes,
    int VisitasProgramadas,
    /// <summary>
    /// Se cuentan los requisitos visibles de Empresa y de Trabajador, incluidos los de las Empresas
    /// subcontratistas de la cadena y los de eventos. Los que faltan también cuentan en el denominador. La tasa no mide los
    /// Trabajadores bloqueados (<see cref="TrabajadoresBloqueados"/>) ni los Centros de Trabajo con bloqueo de la
    /// plataforma (<see cref="CentrosBloqueados"/>). Sin ningún par exigido no hay nada que medir
    /// (<see cref="SinDatos"/>) y el 100 que queda es un valor neutro que no se pinta, igual que con
    /// <see cref="SinCarteraAsignada"/>.
    /// </summary>
    int TasaCumplimientoDocumental,
    int VisitasUrgentes = 0,
    bool SinCarteraAsignada = false,
    /// <summary>Trabajadores dados de alta desde el día 1 del mes en curso (mockup Inicio TALVEG, pista del KPI "Trabajadores activos") — EntidadBase.CreadoEnUtc, sin campo nuevo.</summary>
    int TrabajadoresNuevosEsteMes = 0,
    /// <summary>
    /// Centros de Trabajo del alcance cuyo estado, calculado con
    /// <see cref="ICalculoEstadoCentroService"/> (el mismo criterio que la tabla
    /// de Centros, el Centro 360 y la cola de /bandeja), es
    /// <see cref="EstadoCentro.Bloqueado"/>. Desde 2026-10-03 solo lo causa la plataforma del Cliente empresarial: una
    /// acreditación vencida allí o Rechazada por ella y aplicable a ese Centro (D-7 del piloto Outbound); los documentos
    /// de Trabajador y de Empresa bloquean a Trabajadores, no al Centro (<see cref="TrabajadoresBloqueados"/>). Con uno o
    /// más, el Tenant no está al día aunque <see cref="TasaCumplimientoDocumental"/> sea alta.
    /// </summary>
    int CentrosBloqueados = 0,
    /// <summary>
    /// Sin requisitos de Empresa ni de Trabajador en los Centros de Trabajo visibles, el 100 de
    /// <see cref="TasaCumplimientoDocumental"/> es «nada que medir», nunca «al día», y no se presenta como organización en
    /// verde. Es la misma lectura que el <c>null</c> de <see cref="FraccionCumplimiento.Porcentaje"/> en Centros y Empresas.
    /// </summary>
    bool SinDatos = false,
    /// <summary>Documentos de Trabajador sin vigencia confirmada.</summary>
    int DocumentosSinConfirmar = 0,
    /// <summary>Documentos de Trabajador confirmados como que no caducan.</summary>
    int DocumentosSinCaducidad = 0,
    /// <summary>
    /// Trabajadores distintos, del alcance, bloqueados en al menos un Centro por un documento bloqueante ausente o que ya no vale
    /// con las condiciones de ese Centro (<see cref="IEvaluacionDeAccesoPorCentroService"/>: la misma regla y los mismos datos que
    /// Mi trabajo). «Bloqueado» es un estado del Trabajador, nunca del Centro (2026-10-03). Con uno o más, el Tenant no está al día
    /// aunque <see cref="TasaCumplimientoDocumental"/> sea alta. Un voluntario inactivo no cuenta.
    /// </summary>
    int TrabajadoresBloqueados = 0,
    /// <summary>
    /// La fracción de los pares exigidos por los Centros visibles (<see cref="CumplimientoExigidoDelAmbito"/>).
    /// Null equivale a <see cref="FraccionCumplimiento.SinRequisitos"/>.
    /// </summary>
    FraccionCumplimiento? CumplimientoExigido = null,
    /// <summary>
    /// Hay trabajo documental que la tasa no ve: un Documento de Empresa vencido o urgente, o un Centro de Trabajo del alcance
    /// que no está al día (Urgente, Vencido, Faltante, Pendiente en plataforma o Bloqueado). Con él, Inicio no pinta el 100 %
    /// (decisión Outbound 3, 2026-10-16). <see cref="EstadoDocumento.Proximo"/> y <see cref="EstadoCentro.Proximo"/> no
    /// cuentan: son el umbral «todavía no urgente» que la cola de trabajo deja fuera, y el anillo los cuenta como al día.
    /// </summary>
    bool TienePendientesDocumentales = false,
    /// <summary>Documentos de Empresa vencidos según Alertas. La tasa cuenta los requisitos exigidos en cada Centro de Trabajo.</summary>
    int DocumentosEmpresaVencidos = 0,
    /// <summary>Documentos de Empresa en estado Urgente, con la selección de Alertas.</summary>
    int DocumentosEmpresaUrgentes = 0,
    /// <summary>Documentos de Empresa en estado Próximo, con la selección de Alertas.</summary>
    int DocumentosEmpresaProximos = 0,
    /// <summary>Clientes empresariales del alcance. Inicio ofrece «Desglosar por Cliente» solo con más de uno.</summary>
    int ClientesEmpresarialesEnAlcance = 0,
    /// <summary>Documentos de Empresa vigentes, con la selección de Alertas sin cota de fecha.</summary>
    int DocumentosEmpresaVigentes = 0,
    /// <summary>
    /// De los <see cref="DocumentosSinConfirmar"/>, los que algún Centro de Trabajo da por urgentes con su periodicidad: Alertas los
    /// enseña como Urgente, pero siguen sin confirmar y no suben la tasa.
    /// </summary>
    int DocumentosSinConfirmarUrgentesEnUnCentro = 0,
    /// <summary>Lo mismo que <see cref="DocumentosSinConfirmarUrgentesEnUnCentro"/>, en estado Próximo.</summary>
    int DocumentosSinConfirmarProximosEnUnCentro = 0,
    /// <summary>
    /// Vencidos por la fecha propia del Documento, de Trabajador y de Empresa, sin los que solo un Centro de Trabajo adelanta. Es
    /// lo que sabe filtrar <c>/documentos?estado=Vencido</c>.
    /// </summary>
    int DocumentosVencidosPorFechaPropia = 0)
{
    /// <summary>
    /// Vencidos de la Empresa gestionada tal como los cuentan Alertas y Mi trabajo: de Trabajador y de Empresa. Es la cifra
    /// por Tenant de Inicio y de Visión de cartera; <see cref="DocumentosVencidos"/> solo cuenta los de Trabajador.
    /// </summary>
    public int VencidosComoEnAlertas => DocumentosVencidos + DocumentosEmpresaVencidos;

    /// <summary>Urgentes de Trabajador y de Empresa, como en Alertas y en Mi trabajo («Por vencer»).</summary>
    public int UrgentesComoEnAlertas => DocumentosUrgentes + DocumentosEmpresaUrgentes + DocumentosSinConfirmarUrgentesEnUnCentro;

    /// <summary>Próximos de Trabajador y de Empresa, como en Alertas.</summary>
    public int ProximosComoEnAlertas => DocumentosProximos + DocumentosEmpresaProximos + DocumentosSinConfirmarProximosEnUnCentro;

    /// <summary>La fracción de la tasa (<see cref="CumplimientoExigido"/>).</summary>
    public FraccionCumplimiento Fraccion => CumplimientoExigido ?? FraccionCumplimiento.SinRequisitos;

    /// <summary>Requisitos de Trabajador y Empresa del ámbito efectivo. Nulo si no se ha medido.</summary>
    public FraccionCumplimiento? ExigiblesDeInicio { get; init; }

    /// <summary>En cartera parcial el listado ejecutivo solo puede usar estos pares ya filtrados.</summary>
    internal IReadOnlyDictionary<Guid, FraccionCumplimiento>? ExigiblesPorCentro { get; init; }

    public int DocumentosEnToleranciaMensual { get; init; }
    public int DocumentosEmpresaEnToleranciaMensual { get; init; }
    public int ParesExigidosSinDocumento { get; init; }

    /// <summary>Desglose de los documentos recibidos, incluidos los voluntarios y el histórico.</summary>
    public FraccionCumplimiento Recibidos => CumplimientoDocumental.Evaluar(
        [
            (EstadoDocumento.EnToleranciaMensual, DocumentosEnToleranciaMensual),
            (EstadoDocumento.Vigente, DocumentosVigentes), (EstadoDocumento.Proximo, DocumentosProximos),
            (EstadoDocumento.Urgente, DocumentosUrgentes), (EstadoDocumento.Vencido, DocumentosVencidos),
            (EstadoDocumento.SinConfirmar, DocumentosSinConfirmar), (EstadoDocumento.SinCaducidad, DocumentosSinCaducidad)
        ]);

    /// <summary>Documentos de Trabajador medidos por estado, histórico incluido. No es el denominador de la tasa.</summary>
    public int DocumentosDeTrabajador => DocumentosEnToleranciaMensual + DocumentosVigentes + DocumentosProximos + DocumentosUrgentes
        + DocumentosVencidos + DocumentosSinConfirmar + DocumentosSinCaducidad;
}

/// <summary>
/// Los seis KPI del Dashboard (ver Project-Hydra-Negocio/tecnico/DATABASE.md, hoja "Dashboard" del Excel
/// original). El semáforo de cada documento se calcula en memoria con
/// CalculadoraEstadoDocumento, la misma función que usan las tablas de
/// Documentos sobre la fecha propia; aquí cuenta además la fecha que adelanta un
/// Centro de Trabajo, así que las dos cifras pueden no coincidir. Los 4 contadores de documentos solo cuentan
/// Documentos de Trabajador, con la misma selección que Alertas
/// (<see cref="DocumentosConAlertaDeVigencia.DeTrabajador"/>); los vencimientos de
/// Empresa van aparte (<c>DocumentosEmpresa*</c>) y se suman en la cifra por Tenant
/// (<see cref="KpisDashboardDto.VencidosComoEnAlertas"/>), que así es la de Alertas y Mi trabajo.
/// Un documento que un Centro de Trabajo visible da por vencido antes que su propia fecha cuenta con la del Centro, como en
/// Alertas y como en el acceso (<see cref="VencimientosEnCentros"/>). La tasa no sale de estos recuentos, sino de lo que exigen los Centros.
///
/// <para>
/// El porcentaje es documental y no decide si el Tenant está al día: los
/// Trabajadores bloqueados (<see cref="KpisDashboardDto.TrabajadoresBloqueados"/>, con
/// <see cref="IEvaluacionDeAccesoPorCentroService"/>) y los Centros de Trabajo con bloqueo de la plataforma
/// (<see cref="KpisDashboardDto.CentrosBloqueados"/>, con <see cref="ICalculoEstadoCentroService"/>) se cuentan aparte sobre los
/// Centros del alcance, en una sola llamada por lotes cada uno — su número de consultas no crece con el de
/// Centros (<c>KpisCentrosBloqueadosBajoRlsTests</c>).
/// </para>
/// </summary>
public class ObtenerKpisDashboardQueryHandler(ICentrosQueryContext centrosContext, IConfiguracionQueryContext configuracionContext, IDocumentosQueryContext documentosContext, ITrabajadoresQueryContext trabajadoresContext, IVisitasQueryContext visitasContext, IAlcanceDatosService alcanceDatos, ICalculoEstadoCentroService calculoEstadoCentro, IEvaluacionDeAccesoPorCentroService evaluacionDeAcceso, IEmpresasQueryContext empresasContext, ITiposDocumentoQueryContext tiposDocumentoContext, IProyectosQueryContext proyectosContext, IAsignacionesQueryContext asignacionesContext, ILectorEstadoCentros? lectorEstadoCentros = null, MemoParametrosSistema? memoParametros = null, ISender? consultas = null)
    : IRequestHandler<ObtenerKpisDashboardQuery, KpisDashboardDto>
{
    /// <summary>
    /// Etiquetas SQL (<c>TagWith</c>) de los recuentos propios de los KPI: identifican sus sentencias en los tests que
    /// cuentan cuántas se lanzan por tabla, porque la evaluación de acceso y el estado de los Centros también leen
    /// Trabajadores y Centros. Cada una debe salir en una sola sentencia por carga de Inicio.
    /// </summary>
    public const string EtiquetaRecuentoTrabajadores = "kpis-inicio-trabajadores";

    /// <inheritdoc cref="EtiquetaRecuentoTrabajadores"/>
    public const string EtiquetaRecuentoCentros = "kpis-inicio-centros";

    /// <inheritdoc cref="EtiquetaRecuentoTrabajadores"/>
    public const string EtiquetaRecuentoVisitas = "kpis-inicio-visitas";

    /// <summary>Trabajadores activos y nuevos este mes, en una sola fila agregada; sin ningún Trabajador no hay fila.</summary>
    public record RecuentoTrabajadores(int Activos, int NuevosEsteMes);

    /// <summary>Visitas programadas y urgentes, en una sola fila agregada; sin ninguna Visita no hay fila.</summary>
    public record RecuentoVisitas(int Programadas, int Urgentes);

    /// <summary>
    /// Los dos recuentos sobre las filas ya filtradas por alcance (y, en Visitas, por actividad), en una sola sentencia
    /// agrupando por una constante. Públicos para comprobar sin conexión que cada par se traduce a una sola SQL.
    /// </summary>
    public static IQueryable<RecuentoTrabajadores> RecuentoDeTrabajadores(IQueryable<Trabajador> trabajadores, DateTime inicioDeMes) =>
        trabajadores.GroupBy(_ => 1).Select(g => new RecuentoTrabajadores(g.Count(), g.Count(t => t.CreadoEnUtc >= inicioDeMes)));

    /// <inheritdoc cref="RecuentoDeTrabajadores"/>
    public static IQueryable<RecuentoVisitas> RecuentoDeVisitas(IQueryable<Visita> visitasActivas, DateOnly limiteAvisoVisita) =>
        visitasActivas.GroupBy(_ => 1).Select(g => new RecuentoVisitas(g.Count(), g.Count(v => v.FechaInicio <= limiteAvisoVisita)));

    /// <summary>
    /// Una sola medición para Inicio, Visión de cartera y la tasa de Outbound. El agregado materializado
    /// requiere cobertura completa. En otro caso se comparten las lecturas con el estado de los Centros.
    /// </summary>
    private async Task<(IReadOnlyList<EstadoCentro> Estados, MedicionExigible Medicion,
        IReadOnlyDictionary<Guid, FraccionCumplimiento>? PorCentro)> EstadosDeCentrosAsync(
        Dictionary<Guid, Guid> clientePorCentro, Dictionary<Guid, Guid> empresaPorCentro,
        IReadOnlyList<Guid>? trabajadores, IReadOnlyList<Guid>? empresas, CancellationToken cancellationToken)
    {
        if (clientePorCentro.Count == 0)
            return ([], new MedicionExigible(FraccionCumplimiento.SinRequisitos, 0), null);

        var leidos = lectorEstadoCentros is null
            ? new Dictionary<Guid, EstadoCentroLeido>()
            : await lectorEstadoCentros.LeerAsync(clientePorCentro.Keys, cancellationToken);

        if (leidos.Count == clientePorCentro.Count && consultas is not null
            && await consultas.Send(new ObtenerCumplimientoExigidoTenantQuery(clientePorCentro.Keys.ToHashSet()), cancellationToken) is { } guardada)
            return (leidos.Values.Select(l => l.Estado).ToList(), guardada, null);

        var lote = await calculoEstadoCentro.CalcularConParesAsync(clientePorCentro, cancellationToken, empresaPorCentro);
        var estados = clientePorCentro.Keys.Select(id => leidos.TryGetValue(id, out var fila)
            ? fila.Estado : lote.Estados[id].Estado).ToList();
        var personasVisibles = trabajadores?.ToHashSet();
        var empresasVisibles = empresas?.ToHashSet();
        var pares = lote.Pares.Where(p => clientePorCentro.ContainsKey(p.CentroId)
            && (personasVisibles is null || personasVisibles.Contains(p.TrabajadorId))).ToList();
        var coberturaCompleta = await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken);
        var subcontratas = !coberturaCompleta && lote.Vinculos.Any(v => v.PorSubcontrata)
            ? (await alcanceDatos.ObtenerSubcontrataIdsVisiblesAsync(cancellationToken))?.ToHashSet()
            : null;
        // Como Centro 360, cada vínculo tiene su propia puerta. La Empresa del Centro también puede
        // aportar un pendiente sin Trabajadores. Una Empresa visible por dos vías solo aporta un par.
        bool EmpresaVisible(ParDocumentalDeEmpresaExigido par)
        {
            if (!empresaPorCentro.TryGetValue(par.CentroId, out var principal)) return false;
            var directa = empresasVisibles is null || empresasVisibles.Contains(par.EmpresaId);
            if (coberturaCompleta) return directa;
            if (directa && (principal == par.EmpresaId || lote.Vinculos.Contains((par.CentroId, par.EmpresaId, false))))
                return true;
            return subcontratas?.Contains(par.EmpresaId) == true && lote.Vinculos.Contains((par.CentroId, par.EmpresaId, true));
        }

        var porCentro = CumplimientoDocumental.PorCentro(pares, lote.Empresas.Where(EmpresaVisible));
        return (estados, new MedicionExigible(FraccionCumplimiento.Sumar(porCentro.Values), pares.Count),
            coberturaCompleta ? null : porCentro);
    }

    public async Task<KpisDashboardDto> Handle(ObtenerKpisDashboardQuery request, CancellationToken cancellationToken)
    {
        // La cartera universal puede abarcar Centros propios sin ningún Cliente empresarial.
        var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        var sinCarteraAsignada = clienteIdsVisibles is { Count: 0 }
            && !await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken);

        var trabajadorIdsVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);

        var trabajadoresQuery = trabajadoresContext.Trabajadores.TagWith(EtiquetaRecuentoTrabajadores);
        if (trabajadorIdsVisibles is not null) trabajadoresQuery = trabajadoresQuery.Where(t => trabajadorIdsVisibles.Contains(t.Id));

        // Los dos recuentos de Trabajadores en una sola sentencia (agrupación por una constante): el mismo filtro de
        // alcance para los dos. Sin ningún Trabajador no hay grupo y los dos valen 0.
        var (anyoActual, mesActual) = CorteDeMesDeNegocio.MesDe(DateTime.UtcNow);
        var inicioDeMes = CorteDeMesDeNegocio.InicioEnUtc(anyoActual, mesActual);
        var recuentoTrabajadores = await RecuentoDeTrabajadores(trabajadoresQuery, inicioDeMes).FirstOrDefaultAsync(cancellationToken);
        var trabajadoresActivos = recuentoTrabajadores?.Activos ?? 0;
        var trabajadoresNuevosEsteMes = recuentoTrabajadores?.NuevosEsteMes ?? 0;

        var centrosQuery = centrosContext.Centros.TagWith(EtiquetaRecuentoCentros);
        if (centroIdsVisibles is not null) centrosQuery = centrosQuery.Where(c => centroIdsVisibles.Contains(c.Id));
        var centrosDelAlcance = await centrosQuery.Select(c => new
        {
            c.Id,
            ClienteEmpresarial = c.ClienteId,
            c.EmpresaId
        }).ToListAsync(cancellationToken);
        var centroIds = centrosDelAlcance.Select(c => c.Id).ToList();
        var centros = centroIds.Count;

        // Cuántos Clientes empresariales hay en el alcance: «Desglosar por Cliente» solo tiene sentido con más de uno (un
        // usuario de Cliente empresarial ve siempre el suyo). Con alcance acotado es su lista; sin acotar, los Clientes
        // empresariales con algún Centro de Trabajo, contados sobre los Centros ya leídos y no con otra sentencia.
        var clientesEmpresariales = clienteIdsVisibles?.Count
            ?? centrosDelAlcance.Select(c => c.ClienteEmpresarial).Distinct().Count();

        // D-7: una acreditación Rechazada aplicable (y cualquier otra causa
        // bloqueante) pone el Centro en Bloqueado. Mismo servicio, sin copiar
        // la lista de causas, y solo sobre los Centros del alcance ya filtrado.
        var empresaIdsVisibles = await alcanceDatos.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        var (estadosCentro, medicion, porCentro) = await EstadosDeCentrosAsync(
            centrosDelAlcance.ToDictionary(c => c.Id, c => c.ClienteEmpresarial),
            centrosDelAlcance.ToDictionary(c => c.Id, c => c.EmpresaId),
            trabajadorIdsVisibles, empresaIdsVisibles, cancellationToken);
        var exigido = medicion.Total;
        var centrosBloqueados = estadosCentro.Count(e => e == EstadoCentro.Bloqueado);

        // Trabajadores bloqueados: la regla única por Centro, sobre los Centros del alcance. Un Trabajador bloqueado en dos
        // Centros cuenta una vez.
        var evaluacion = centroIds.Count == 0
            ? EvaluacionDeAccesoPorCentro.Vacia
            : await evaluacionDeAcceso.EvaluarAsync(centroIds, cancellationToken);
        var idsBloqueados = evaluacion.Requisitos
            .Where(r => ReglaBloqueoDeAcceso.Bloquea(r.Resultado.Situacion))
            .Select(r => r.TrabajadorId)
            .Distinct()
            .ToList();
        var voluntarios = evaluacion.Asignaciones.Where(a => a.EsVoluntario).Select(a => a.TrabajadorId).ToHashSet();
        var voluntariosBloqueados = idsBloqueados.Where(voluntarios.Contains).ToList();
        var inactivosBloqueados = voluntariosBloqueados.Count == 0
            ? 0
            : await ActividadVoluntarios
                .VoluntariosInactivosIds(trabajadoresContext.Trabajadores, proyectosContext, DiaDeNegocio.Hoy())
                .CountAsync(id => voluntariosBloqueados.Contains(id), cancellationToken);
        var trabajadoresBloqueados = idsBloqueados.Count - inactivosBloqueados;

        var parametros = await configuracionContext.LeerVigenciaAsync(tiposDocumentoContext, cancellationToken, memoParametros);

        var hoyParaVisitas = DiaDeNegocio.Hoy();
        var visitasQuery = visitasContext.Visitas.TagWith(EtiquetaRecuentoVisitas)
            .Where(v => !v.EstaCancelada && v.FechaFin >= hoyParaVisitas); // FS-11: una cancelada no se cuenta
        if (centroIdsVisibles is not null) visitasQuery = visitasQuery.Where(v => centroIdsVisibles.Contains(v.CentroId));

        // Programadas y urgentes en una sola sentencia, sobre las mismas Visitas activas del alcance. Urgentes, con el mismo
        // criterio SQL que ObtenerVisitasQuery(SoloUrgentes=true) (Fase F) — ver el comentario de CalculadoraUrgenciaVisita.
        var limiteAvisoVisita = hoyParaVisitas.AddDays(parametros.Sistema.HorasAvisoVisita / 24);
        var recuentoVisitas = await RecuentoDeVisitas(visitasQuery, limiteAvisoVisita).FirstOrDefaultAsync(cancellationToken);
        var visitasProgramadas = recuentoVisitas?.Programadas ?? 0;
        var visitasUrgentes = recuentoVisitas?.Urgentes ?? 0;

        var hoy = DiaDeNegocio.Hoy();

        // La misma selección que Alertas (y, a través de ella, Mi trabajo): sin documentos de un Trabajador que ya no
        // existe ni de un voluntario inactivo. Antes Inicio contaba su propio universo y un mismo Tenant beneficiario daba
        // otra cifra de vencidos que Alertas y Mi trabajo.
        var documentosQuery = DocumentosConAlertaDeVigencia.DeTrabajador(
            documentosContext, trabajadoresContext, tiposDocumentoContext, proyectosContext, trabajadorIdsVisibles, hoy);

        // Por cada sujeto, estado y fecha, PostgreSQL separa solo las dos reglas
        // de vigencia (mensual y ordinaria), sin multiplicar por tipo. El volumen
        // ya no crece con el histórico documental del Tenant (P1-D1,
        // ConsultasKpiAcotadasBajoRlsTests). El estado de cada par lo sigue
        // decidiendo CalculadoraEstadoDocumento, así que la clasificación es la
        // misma por construcción.
        // Los dos recuentos viajan en la misma sentencia. Se conserva la selección propia de cada uno.
        var deEmpresa = DocumentosConAlertaDeVigencia.DeEmpresa(
            documentosContext, empresasContext, tiposDocumentoContext, empresaIdsVisibles);
        var mensuales = parametros.Mensuales;
        var vigencias = await documentosQuery
            .Select(d => new { DeEmpresa = false, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento })
            .Concat(deEmpresa.Select(d => new { DeEmpresa = true, d.TipoDocumentoId, d.EstadoVigencia, d.FechaVencimiento }))
            .GroupBy(d => new { d.DeEmpresa, Mensual = mensuales.Contains(d.TipoDocumentoId), d.EstadoVigencia, d.FechaVencimiento })
            .Select(g => new { g.Key.DeEmpresa, g.Key.Mensual, g.Key.EstadoVigencia, g.Key.FechaVencimiento, Cantidad = g.Count() })
            .ToListAsync(cancellationToken);

        var documentosPorEstado = vigencias.Where(v => !v.DeEmpresa)
            .GroupBy(v => CalculadoraEstadoDocumento.Calcular(
                v.EstadoVigencia, v.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, v.Mensual ? parametros.Sistema.ToleranciaMensualDias : null))
            .ToDictionary(g => g.Key, g => g.Sum(v => v.Cantidad));

        // Antes de mover nada por Centro: /documentos filtra por la fecha propia del Documento.
        var trabajadorVencidosPorFechaPropia = documentosPorEstado.GetValueOrDefault(EstadoDocumento.Vencido);

        // Los que un Centro visible adelanta hasta dentro del aviso, con la misma lectura que Alertas: cada uno se mueve del estado de
        // su fecha propia al de la fecha del Centro. Más allá del umbral ámbar los dos son Vigente y no hay nada que mover.
        var adelantados = await VencimientosEnCentros.LeerAdelantadosAsync(
            documentosQuery,
            DocumentosConAlertaDeVigencia.DeEmpresaConCualquierVigencia(
                documentosContext, empresasContext, tiposDocumentoContext, empresaIdsVisibles),
            tiposDocumentoContext, asignacionesContext, centrosContext, trabajadoresContext, centroIdsVisibles,
            desde: null, hasta: DocumentosConAlertaDeVigencia.FechaLimite(hoy, parametros.Sistema), cancellationToken);

        EstadoDocumento EstadoCon(DateOnly fecha, Guid tipoId) => CalculadoraEstadoDocumento.Calcular(
            VigenciaDocumento.VenceEl(fecha), hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, parametros.Tolerancia(tipoId));

        var sinConfirmarEnUnCentro = new Dictionary<EstadoDocumento, int>();
        foreach (var adelanto in adelantados.Values.Where(a => !a.EsDeEmpresa))
        {
            var enElCentro = EstadoCon(adelanto.Fecha, adelanto.TipoDocumentoId);
            if (adelanto.FechaDelDocumento is null && enElCentro != EstadoDocumento.Vencido)
            {
                // La fecha de un Centro no confirma la vigencia: si contara como al día, la tasa subiría al acercarse el vencimiento.
                Sumar(sinConfirmarEnUnCentro, enElCentro, 1);
                continue;
            }

            Sumar(documentosPorEstado, adelanto.FechaDelDocumento is { } propia ? EstadoCon(propia, adelanto.TipoDocumentoId) : EstadoDocumento.SinConfirmar, -1);
            Sumar(documentosPorEstado, enElCentro, 1);
        }

        var enTolerancia = documentosPorEstado.GetValueOrDefault(EstadoDocumento.EnToleranciaMensual);
        var vigentes = documentosPorEstado.GetValueOrDefault(EstadoDocumento.Vigente);
        var proximos = documentosPorEstado.GetValueOrDefault(EstadoDocumento.Proximo);
        var urgentes = documentosPorEstado.GetValueOrDefault(EstadoDocumento.Urgente);
        var vencidos = documentosPorEstado.GetValueOrDefault(EstadoDocumento.Vencido);
        var sinConfirmar = documentosPorEstado.GetValueOrDefault(EstadoDocumento.SinConfirmar);
        var sinCaducidad = documentosPorEstado.GetValueOrDefault(EstadoDocumento.SinCaducidad);

        // El aviso de falta de documentos de Trabajador solo cuenta los pares de ese colectivo.
        var paresExigidosSinDocumento = enTolerancia + vigentes + proximos + urgentes + vencidos + sinConfirmar + sinCaducidad == 0
            && !sinCarteraAsignada ? medicion.ParesTrabajador : 0;

        var vencimientosEmpresa = vigencias.Where(v => v.DeEmpresa);
        var empresaPorEstado = vencimientosEmpresa
            .GroupBy(v => CalculadoraEstadoDocumento.Calcular(
                VigenciaDocumento.VenceEl(v.FechaVencimiento!.Value), hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, v.Mensual ? parametros.Sistema.ToleranciaMensualDias : null))
            .ToDictionary(g => g.Key, g => g.Sum(v => v.Cantidad));
        var vencidosPorFechaPropia = trabajadorVencidosPorFechaPropia + empresaPorEstado.GetValueOrDefault(EstadoDocumento.Vencido);
        foreach (var adelanto in adelantados.Values.Where(a => a.EsDeEmpresa))
        {
            // Sin fecha propia no estaba en ningún recuento de Empresa: solo entra.
            if (adelanto.FechaDelDocumento is { } propia)
                Sumar(empresaPorEstado, EstadoCon(propia, adelanto.TipoDocumentoId), -1);
            Sumar(empresaPorEstado, EstadoCon(adelanto.Fecha, adelanto.TipoDocumentoId), 1);
        }

        // Próximo no es un pendiente: es el umbral «todavía no urgente» que la cola deja fuera a propósito
        // (ObtenerBandejaGestorQuery), y con él Inicio decía «Hay pendientes» bajo «Nada pendiente ahora mismo».
        var empresasConAlertas = empresaPorEstado.Any(e => e.Value > 0 && e.Key is (EstadoDocumento.Vencido or EstadoDocumento.Urgente or EstadoDocumento.EnToleranciaMensual));

        return new KpisDashboardDto(
            TrabajadoresActivos: trabajadoresActivos,
            Centros: centros,
            DocumentosVencidos: vencidos,
            DocumentosUrgentes: urgentes,
            DocumentosProximos: proximos,
            DocumentosVigentes: vigentes,
            VisitasProgramadas: visitasProgramadas,
            TasaCumplimientoDocumental: exigido.Porcentaje ?? 100,
            VisitasUrgentes: visitasUrgentes,
            SinCarteraAsignada: sinCarteraAsignada,
            TrabajadoresNuevosEsteMes: trabajadoresNuevosEsteMes,
            CentrosBloqueados: centrosBloqueados,
            SinDatos: exigido.Porcentaje is null,
            DocumentosSinConfirmar: sinConfirmar,
            DocumentosSinCaducidad: sinCaducidad,
            TrabajadoresBloqueados: trabajadoresBloqueados,
            CumplimientoExigido: exigido,
            TienePendientesDocumentales: empresasConAlertas || enTolerancia > 0
                || estadosCentro.Any(e => e is not (EstadoCentro.Vigente or EstadoCentro.Proximo or EstadoCentro.SinGestionCae)),
            DocumentosEmpresaVencidos: empresaPorEstado.GetValueOrDefault(EstadoDocumento.Vencido),
            DocumentosEmpresaUrgentes: empresaPorEstado.GetValueOrDefault(EstadoDocumento.Urgente),
            DocumentosEmpresaProximos: empresaPorEstado.GetValueOrDefault(EstadoDocumento.Proximo),
            ClientesEmpresarialesEnAlcance: clientesEmpresariales,
            DocumentosEmpresaVigentes: empresaPorEstado.GetValueOrDefault(EstadoDocumento.Vigente),
            DocumentosSinConfirmarUrgentesEnUnCentro: sinConfirmarEnUnCentro.GetValueOrDefault(EstadoDocumento.Urgente),
            DocumentosSinConfirmarProximosEnUnCentro: sinConfirmarEnUnCentro.GetValueOrDefault(EstadoDocumento.Proximo),
            DocumentosVencidosPorFechaPropia: vencidosPorFechaPropia)
        {
            ExigiblesDeInicio = request.IncluirExigiblesDeInicio && !sinCarteraAsignada ? exigido : null,
            ExigiblesPorCentro = sinCarteraAsignada ? null : porCentro,
            DocumentosEnToleranciaMensual = enTolerancia,
            DocumentosEmpresaEnToleranciaMensual = empresaPorEstado.GetValueOrDefault(EstadoDocumento.EnToleranciaMensual),
            ParesExigidosSinDocumento = paresExigidosSinDocumento
        };
    }

    // Sin bajar de cero: los recuentos y los adelantos son dos sentencias, y un documento guardado entre ellas solo está en la segunda.
    private static void Sumar(Dictionary<EstadoDocumento, int> recuentos, EstadoDocumento estado, int cuantos) =>
        recuentos[estado] = Math.Max(0, recuentos.GetValueOrDefault(estado) + cuantos);
}
