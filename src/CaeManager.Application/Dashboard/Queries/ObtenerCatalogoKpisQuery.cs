using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.EstadoMaterializado;
using CaeManager.Application.Facturacion;
using CaeManager.Application.Incidencias;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Facturacion;
using CaeManager.Domain.Incidencias;
using CaeManager.Domain.Proyectos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Dashboard.Queries;

[AreaDelEncargo("Dashboard")]
public record ObtenerCatalogoKpisQuery(PeriodoKpi Periodo) : IRequest<CatalogoKpisValoresDto>;

public record CentroCumplimientoDto(Guid CentroId, string CentroNombre, int Porcentaje);

public record GravedadIncidenciaConteoDto(GravedadIncidencia Gravedad, int Cantidad);

/// <summary>
/// Valores del catálogo completo de KPIs para el tenant activo. Expone
/// también los denominadores de cada media/tasa (<c>Total*</c>) porque el
/// fan-out multi-tenant de <see cref="ObtenerDashboardEjecutivoQuery"/>
/// necesita ponderar por volumen al fusionar varios tenants — un promedio
/// simple entre tenants con volúmenes muy distintos daría un resultado
/// engañoso.
/// </summary>
public record CatalogoKpisValoresDto(
    KpisDashboardDto Documental,
    int TotalDocumentosConVigencia,
    double? PorcentajeCumplimientoDocumental,
    int TotalRequeridosCumplimiento,
    IReadOnlyList<CentroCumplimientoDto> CentrosConMenorCumplimiento,
    int IncidenciasAbiertas,
    IReadOnlyList<GravedadIncidenciaConteoDto> IncidenciasPorGravedad,
    double? TiempoMedioResolucionIncidenciasDias,
    int TotalIncidenciasResueltas,
    double? ConfianzaMediaIa,
    decimal CosteIaMesActual,
    /// <summary>
    /// El mayor gasto de IA (USD) de los meses naturales que toca el periodo, cada mes contado entero aunque el periodo
    /// solo coja unos días. Cero si no hay presupuesto configurado: solo sirve para compararse con él.
    /// </summary>
    decimal MayorCosteIaEnUnMesNatural,
    double? TiempoMedioProcesamientoIaMs,
    /// <summary>Cuántas lecturas entran en <see cref="ConfianzaMediaIa"/>: su peso al juntar varios Tenants.</summary>
    int TotalLecturasIaConConfianza,
    /// <summary>Cuántas lecturas entran en <see cref="TiempoMedioProcesamientoIaMs"/>: su peso al juntar varios Tenants.</summary>
    int TotalLecturasIaTerminadas,
    decimal FacturacionEstimadaMesActual,
    KpisBpoDto Bpo,
    /// <summary>
    /// Límite blando configurado en <see cref="Domain.Configuracion.ParametroSistema.PresupuestoMensualIaUsd"/>
    /// para este tenant — <c>null</c> si no se ha configurado ninguno (aviso apagado).
    /// </summary>
    decimal? PresupuestoMensualIaUsd = null)
{
    /// <summary>
    /// Aviso al operador (Horizonte 2.7): true cuando hay presupuesto configurado y algún mes natural de los que toca el
    /// periodo lo supera. El presupuesto es mensual, así que se compara mes a mes y no con la suma del periodo. No bloquea
    /// nada — solo enciende el aviso visual del Dashboard Ejecutivo.
    /// </summary>
    public bool PresupuestoIaExcedido => PresupuestoMensualIaUsd is { } presupuesto && MayorCosteIaEnUnMesNatural > presupuesto;
}

/// <summary>
/// Calcula, para el tenant activo (fijado por <see cref="AmbitoTenantExplicito"/>
/// cuando se llama desde el fan-out multi-tenant, o el tenant de sesión en
/// una carga de un solo tenant), todos los valores del catálogo v1 de
/// KPIs — es la "unidad" que <see cref="ObtenerDashboardEjecutivoQuery"/>
/// llama una vez por tenant.
///
/// Calcular las 5 sub-áreas siempre (aunque el usuario solo haya
/// seleccionado 2 KPIs) es más caro que <see cref="ObtenerKpisDashboardQuery"/>;
/// aceptado para v1 (YAGNI) — si el rendimiento lo exige, una fase futura
/// puede recibir la lista de códigos seleccionados y calcular solo esas
/// sub-áreas.
/// </summary>
public class ObtenerCatalogoKpisQueryHandler(
    ICentrosQueryContext centrosContext, IDocumentosIaQueryContext documentosIaContext,
    ICalculoEstadoCentroService calculoEstadoCentro, IFacturacionQueryContext facturacionContext,
    IIncidenciasQueryContext incidenciasContext, IAlcanceDatosService alcanceDatos, IMediator mediator,
    IAsignacionesQueryContext asignacionesContext, IDocumentosQueryContext documentosContext,
    IProyectosQueryContext proyectosContext, ITrabajadoresQueryContext trabajadoresContext,
    IVisitasQueryContext visitasContext, IConfiguracionQueryContext configuracionContext,
    ILectorCumplimientoDeDireccion? lectorEstado = null, IAltasCentro? altasCentro = null)
    : IRequestHandler<ObtenerCatalogoKpisQuery, CatalogoKpisValoresDto>
{
    private readonly ILectorCumplimientoDeDireccion lector = lectorEstado ?? SinLectorDeCumplimientoDeDireccion.Instancia;

    public async Task<CatalogoKpisValoresDto> Handle(ObtenerCatalogoKpisQuery request, CancellationToken cancellationToken)
    {
        var documental = await mediator.Send(new ObtenerKpisDashboardQuery(), cancellationToken);
        var totalConVigencia = documental.DocumentosDeTrabajador;

        var centroIdsVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);

        var exigido = documental.SinCarteraAsignada ? FraccionCumplimiento.SinRequisitos : documental.Fraccion;
        var (_, _, centrosConMenorCumplimiento) =
            await CalcularCumplimientoAsync(centroIdsVisibles, cancellationToken, documental);

        var (incidenciasAbiertas, incidenciasPorGravedad, tiempoMedioResolucionDias, totalIncidenciasResueltas) =
            await CalcularIncidenciasAsync(centroIdsVisibles, cancellationToken);

        var (confianzaMedia, lecturasConConfianza, costeMes, tiempoMedioMs, lecturasTerminadas) = await CalcularIaAsync(request.Periodo, cancellationToken);

        var facturacionEstimada = await CalcularFacturacionEstimadaAsync(request.Periodo, cancellationToken);

        var bpo = await mediator.Send(new ObtenerKpisBpoQuery(request.Periodo), cancellationToken);

        var presupuestoMensualIaUsd = (await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken)).PresupuestoMensualIaUsd;
        var mayorCosteIaMensual = presupuestoMensualIaUsd is null
            ? 0m
            : await CalcularMayorCosteIaMensualAsync(request.Periodo, cancellationToken);

        return new CatalogoKpisValoresDto(
            Documental: documental,
            TotalDocumentosConVigencia: totalConVigencia,
            PorcentajeCumplimientoDocumental: exigido.Porcentaje,
            TotalRequeridosCumplimiento: exigido.Requeridos,
            CentrosConMenorCumplimiento: centrosConMenorCumplimiento,
            IncidenciasAbiertas: incidenciasAbiertas,
            IncidenciasPorGravedad: incidenciasPorGravedad,
            TiempoMedioResolucionIncidenciasDias: tiempoMedioResolucionDias,
            TotalIncidenciasResueltas: totalIncidenciasResueltas,
            ConfianzaMediaIa: confianzaMedia,
            CosteIaMesActual: costeMes,
            MayorCosteIaEnUnMesNatural: mayorCosteIaMensual,
            TiempoMedioProcesamientoIaMs: tiempoMedioMs,
            TotalLecturasIaConConfianza: lecturasConConfianza,
            TotalLecturasIaTerminadas: lecturasTerminadas,
            FacturacionEstimadaMesActual: facturacionEstimada,
            Bpo: bpo,
            PresupuestoMensualIaUsd: presupuestoMensualIaUsd);
    }

    /// <summary>
    /// Para el listado por Centro solo se admite el estado completo con cobertura del Tenant propietario.
    /// En cartera parcial, la ausencia de pares visibles nunca se rellena con el agregado de Centro 360.
    /// </summary>
    internal async Task<(double? Porcentaje, int TotalRequeridos, IReadOnlyList<CentroCumplimientoDto> CentrosConMenorCumplimiento)>
        CalcularCumplimientoAsync(IReadOnlyList<Guid>? centroIdsVisibles, CancellationToken cancellationToken,
            KpisDashboardDto documental)
    {
        if (documental.SinCarteraAsignada) return (null, 0, []);
        var centrosQuery = centrosContext.Centros.AsQueryable();
        if (centroIdsVisibles is not null)
            centrosQuery = centrosQuery.Where(c => centroIdsVisibles.Contains(c.Id));

        var centros = await centrosQuery.Select(c => new { c.Id, c.Nombre }).ToListAsync(cancellationToken);
        if (centros.Count == 0)
            return (null, 0, []);

        var ids = centros.Select(c => c.Id).ToList();
        var cumplimientoPorCentro = new Dictionary<Guid, FraccionCumplimiento>();
        if (await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken))
        {
            foreach (var (id, fraccion) in await lector.CumplimientoDeCentrosAsync(ids, cancellationToken))
                cumplimientoPorCentro[id] = fraccion;
            var sinLeer = ids.Where(id => !cumplimientoPorCentro.ContainsKey(id)).ToList();
            if (sinLeer.Count > 0)
                foreach (var (id, fraccion) in await calculoEstadoCentro.CalcularCumplimientoAsync(sinLeer, cancellationToken))
                    cumplimientoPorCentro[id] = fraccion;
        }
        else if (documental.ExigiblesPorCentro is { } visibles)
        {
            foreach (var id in ids)
                if (visibles.TryGetValue(id, out var fraccion))
                    cumplimientoPorCentro[id] = fraccion;
        }

        var totalAlDia = cumplimientoPorCentro.Values.Sum(f => f.AlDia);
        var totalRequeridos = cumplimientoPorCentro.Values.Sum(f => f.Requeridos);
        double? porcentaje = totalRequeridos == 0 ? null : totalAlDia * 100.0 / totalRequeridos;

        var centrosConMenorCumplimiento = centros
            .Select(c => new { c.Id, c.Nombre, Fraccion = cumplimientoPorCentro.GetValueOrDefault(c.Id) })
            .Where(c => c.Fraccion is { Requeridos: > 0 })
            .OrderBy(c => c.Fraccion!.Porcentaje)
            .ThenBy(c => c.Nombre, StringComparer.Ordinal)
            .ThenBy(c => c.Id)
            .Take(5)
            .Select(c => new CentroCumplimientoDto(c.Id, c.Nombre, c.Fraccion!.Porcentaje!.Value))
            .ToList();

        return (porcentaje, totalRequeridos, centrosConMenorCumplimiento);
    }

    internal async Task<(int Abiertas, IReadOnlyList<GravedadIncidenciaConteoDto> PorGravedad, double? TiempoMedioResolucionDias, int TotalResueltas)>
        CalcularIncidenciasAsync(IReadOnlyList<Guid>? centroIdsVisibles, CancellationToken cancellationToken)
    {
        // Las mismas que el listado de Incidencias: quien alcanza el Tenant entero cuenta también las de Centros eliminados,
        // que la lista de Centros de una cartera universal no trae.
        var incidenciasQuery = incidenciasContext.Incidencias.AsQueryable();
        if (centroIdsVisibles is not null
            && !await alcanceDatos.VeIncidenciasDeCentrosEliminadosAsync(cancellationToken))
            incidenciasQuery = incidenciasQuery.Where(i => centroIdsVisibles.Contains(i.CentroId));

        var abiertas = await incidenciasQuery.CountAsync(i => !i.Resuelta, cancellationToken);

        var porGravedad = await incidenciasQuery
            .GroupBy(i => i.Gravedad)
            .OrderBy(g => g.Key)
            .Select(g => new GravedadIncidenciaConteoDto(g.Key, g.Count()))
            .ToListAsync(cancellationToken);

        var resueltas = await incidenciasQuery
            .Where(i => i.Resuelta && i.ResueltaEnUtc != null)
            .Select(i => new { i.CreadoEnUtc, ResueltaEnUtc = i.ResueltaEnUtc!.Value })
            .ToListAsync(cancellationToken);

        double? tiempoMedioResolucionDias = resueltas.Count == 0
            ? null
            : resueltas.Average(r => (r.ResueltaEnUtc - r.CreadoEnUtc).TotalDays);

        return (abiertas, porGravedad, tiempoMedioResolucionDias, resueltas.Count);
    }

    private async Task<(double? ConfianzaMedia, int LecturasConConfianza, decimal CosteMes, double? TiempoMedioMs, int LecturasTerminadas)>
        CalcularIaAsync(PeriodoKpi periodo, CancellationToken cancellationToken)
    {
        var auditoriasQuery = documentosIaContext.AuditoriasExtraccionIa
            .Where(a => a.CreadaEnUtc >= periodo.InicioUtc && a.CreadaEnUtc < periodo.FinUtc);

        // En una sola consulta: una lectura que termine entre dos daría una media con el peso de otro conjunto. Una sin terminar aún
        // no tiene confianza ni tiempo, y la de un listado de personal no da confianza: contarlas como cero bajaría las dos medias.
        // Una cerrada sin proveedor (cancelada o sin lectura) tampoco da confianza, y el tiempo de una cancelada es el que se esperó.
        var totales = await auditoriasQuery.GroupBy(_ => 1).Select(g => new
        {
            Coste = g.Sum(a => (a.CosteEstimado ?? 0) + (a.CosteEstimadoOcr ?? 0)),
            Terminadas = g.Count(a => a.ProveedorCodigo != AuditoriaExtraccionIa.ProveedorReserva
                && a.Incidencias != AuditoriaExtraccionIa.IncidenciaInterrumpida),
            Tiempo = g.Sum(a => a.ProveedorCodigo != AuditoriaExtraccionIa.ProveedorReserva
                && a.Incidencias != AuditoriaExtraccionIa.IncidenciaInterrumpida ? a.TiempoProcesamientoMs : 0L),
            ConConfianza = g.Count(a => a.ProveedorCodigo != AuditoriaExtraccionIa.ProveedorReserva
                && a.ProveedorCodigo != AuditoriaExtraccionIa.ProveedorNinguno
                && a.TipoEsperado != AuditoriaExtraccionIa.TipoListadoDePersonal),
            Confianza = g.Sum(a => a.ProveedorCodigo != AuditoriaExtraccionIa.ProveedorReserva
                && a.ProveedorCodigo != AuditoriaExtraccionIa.ProveedorNinguno
                && a.TipoEsperado != AuditoriaExtraccionIa.TipoListadoDePersonal ? (long)a.ConfianzaGeneral : 0L),
        }).SingleOrDefaultAsync(cancellationToken);

        return totales is null
            ? (null, 0, 0m, null, 0)
            : (Media(totales.Confianza, totales.ConConfianza), totales.ConConfianza, totales.Coste,
                Media(totales.Tiempo, totales.Terminadas), totales.Terminadas);

        static double? Media(long suma, int cuantas) => cuantas == 0 ? null : (double)suma / cuantas;
    }

    /// <summary>
    /// El mayor gasto de IA de los meses naturales que toca el periodo. Cada mes se suma entero, también los días que el
    /// periodo deja fuera: el presupuesto es de un mes natural y medio mes no dice si se ha superado.
    /// </summary>
    internal async Task<decimal> CalcularMayorCosteIaMensualAsync(PeriodoKpi periodo, CancellationToken cancellationToken)
    {
        var mayor = 0m;
        foreach (var (anyo, mes) in periodo.MesesQueAbarca())
        {
            var inicio = CorteDeMesDeNegocio.InicioEnUtc(anyo, mes);
            var fin = CorteDeMesDeNegocio.FinEnUtc(anyo, mes);
            var costeDelMes = await documentosIaContext.AuditoriasExtraccionIa
                .Where(a => a.CreadaEnUtc >= inicio && a.CreadaEnUtc < fin)
                .SumAsync(a => (a.CosteEstimado ?? 0) + (a.CosteEstimadoOcr ?? 0), cancellationToken);
            mayor = Math.Max(mayor, costeDelMes);
        }

        return mayor;
    }

    /// <summary>
    /// Suma el resumen de facturación estimada del período para todos los Clientes que
    /// tienen al menos una <c>TarifaCliente</c> configurada.
    ///
    /// Antes llamaba a <see cref="ObtenerResumenFacturacionQuery"/> (varias sub-queries
    /// cada una) una vez por Cliente-con-tarifa y por mes del periodo — un Dashboard
    /// Ejecutivo de una consultora con varios tenants, cada uno con varios clientes
    /// facturables, disparaba cientos de idas y vueltas a la base de datos en una sola
    /// carga de página (Horizonte 2.7, revisión de N+1 en las vistas de la ventana
    /// 73-93). Aquí se recalculan las mismas 7 fórmulas de <c>ConceptoFacturable</c> que
    /// esa Query, pero agrupadas por Cliente empresarial y mes. Las altas se leen en bloque
    /// con el mismo cierre e historial de actividad que en el resumen mensual —
    /// igual "para toda la página en vez de una consulta por fila" que
    /// <c>ObtenerEmpresasQuery.CalcularCumplimientoPorEmpresaAsync</c> — en vez de una
    /// consulta por cliente. El cálculo por cliente individual (pantalla de Facturación)
    /// sigue viviendo en <see cref="ObtenerResumenFacturacionQuery"/>.
    ///
    /// Igual que esa Query, los tres conceptos de Proyecto (técnicos, gestiones y días abiertos) solo cuentan
    /// obras: un Proyecto de tipo <see cref="Domain.Proyectos.TipoProyecto.Evento"/> no se factura, y ningún importe
    /// de evento entra en esta estimación (decisión de producto de 2026-10-15). Interna para que los tests la ejerciten
    /// sin montar los trece contextos de <see cref="Handle"/>.
    /// </summary>
    internal async Task<decimal> CalcularFacturacionEstimadaAsync(PeriodoKpi periodo, CancellationToken cancellationToken)
    {
        var clienteIdsVisibles = await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken);

        var tarifasQuery = facturacionContext.TarifasCliente.AsQueryable();
        if (clienteIdsVisibles is not null)
            tarifasQuery = tarifasQuery.Where(t => clienteIdsVisibles.Contains(t.ClienteId));

        var tarifas = await tarifasQuery
            .Select(t => new { t.ClienteId, t.Concepto, t.PrecioUnitario })
            .ToListAsync(cancellationToken);

        if (tarifas.Count == 0) return 0m;

        var clienteIds = tarifas.Select(t => t.ClienteId).Distinct().ToList();
        var conceptosUsados = tarifas.Select(t => t.Concepto).Distinct().ToList();

        var centros = await centrosContext.Centros
            .Where(c => clienteIds.Contains(c.ClienteId))
            .Select(c => new { c.Id, c.ClienteId })
            .ToListAsync(cancellationToken);
        var clientePorCentro = centros.ToDictionary(c => c.Id, c => c.ClienteId);
        var centroIds = centros.Select(c => c.Id).ToList();

        // Igual que ObtenerResumenFacturacionQuery: un periodo arbitrario se resuelve
        // sumando los meses naturales que toca (se prefiere sumar de más y decirlo a
        // inventar un prorrateo que nadie ha decidido).
        var unidadesPorClienteYConcepto = new Dictionary<(Guid ClienteId, ConceptoFacturable Concepto), int>();

        foreach (var (anyo, mes) in periodo.MesesQueAbarca())
        {
            var inicio = CorteDeMesDeNegocio.InicioEnUtc(anyo, mes);
            var fin = CorteDeMesDeNegocio.FinEnUtc(anyo, mes);
            var inicioFecha = new DateOnly(anyo, mes, 1);
            var finFecha = inicioFecha.AddMonths(1).AddDays(-1);

            foreach (var concepto in conceptosUsados)
            {
                var porCliente = concepto switch
                {
                    ConceptoFacturable.TrabajadorActivo =>
                        await ContarTrabajadoresActivosPorClienteAsync(centroIds, clientePorCentro, inicioFecha, finFecha, cancellationToken),
                    ConceptoFacturable.AltaCentro =>
                        await ContarAltasCentroPorClienteAsync(clienteIds, inicio, fin, cancellationToken),
                    ConceptoFacturable.VisitaTrabajadorExtranjero =>
                        await ContarVisitasExtranjeroPorClienteAsync(centroIds, clientePorCentro, inicioFecha, finFecha, cancellationToken),
                    ConceptoFacturable.DocumentoGestionado =>
                        await ContarDocumentosGestionadosPorClienteAsync(centroIds, clientePorCentro, inicioFecha, finFecha, inicio, fin, cancellationToken),
                    ConceptoFacturable.TecnicoAsignadoProyecto =>
                        await ContarTecnicosAsignadosProyectoPorClienteAsync(clienteIds, inicioFecha, finFecha, cancellationToken),
                    ConceptoFacturable.GestionProyectoRealizada =>
                        await ContarGestionesProyectoPorClienteAsync(clienteIds, inicio, fin, cancellationToken),
                    ConceptoFacturable.DiaProyectoAbierto =>
                        await ContarDiasProyectoAbiertoPorClienteAsync(clienteIds, inicioFecha, finFecha, cancellationToken),
                    _ => new Dictionary<Guid, int>()
                };

                foreach (var (clienteId, unidades) in porCliente)
                {
                    var clave = (clienteId, concepto);
                    unidadesPorClienteYConcepto[clave] = unidadesPorClienteYConcepto.GetValueOrDefault(clave) + unidades;
                }
            }
        }

        return tarifas.Sum(t => unidadesPorClienteYConcepto.GetValueOrDefault((t.ClienteId, t.Concepto)) * t.PrecioUnitario);
    }

    private async Task<Dictionary<Guid, int>> ContarTrabajadoresActivosPorClienteAsync(
        IReadOnlyList<Guid> centroIds, IReadOnlyDictionary<Guid, Guid> clientePorCentro,
        DateOnly inicio, DateOnly fin, CancellationToken cancellationToken)
    {
        if (centroIds.Count == 0) return new Dictionary<Guid, int>();

        var filas = await CorteDeMesDeNegocio.AsignacionesEnMes(asignacionesContext.Asignaciones, inicio, fin)
            .Where(a => centroIds.Contains(a.CentroId))
            .Select(a => new { a.CentroId, a.TrabajadorId })
            .Distinct()
            .ToListAsync(cancellationToken);

        return filas
            .GroupBy(f => clientePorCentro[f.CentroId])
            .ToDictionary(g => g.Key, g => g.Select(x => x.TrabajadorId).Distinct().Count());
    }

    private async Task<Dictionary<Guid, int>> ContarAltasCentroPorClienteAsync(
        IReadOnlyList<Guid> clienteEmpresarialIds, DateTime inicio, DateTime fin, CancellationToken cancellationToken)
    {
        if (inicio >= CorteDeMesDeNegocio.InicioAltasConActividadUtc)
        {
            var altas = await (altasCentro ?? throw new InvalidOperationException("Falta la medición de altas."))
                .LeerAsync(inicio, fin, clienteEmpresarialIds, cancellationToken);
            if (altas is not null)
                return altas.Where(a => a.Cobrable).GroupBy(a => a.ClienteEmpresarialId)
                    .ToDictionary(g => g.Key, g => g.Count());
        }

        // Mes anterior a la regla o cierre histórico sin desglose de altas.
        return (await centrosContext.Centros
            .Where(c => clienteEmpresarialIds.Contains(c.ClienteId) && c.CreadoEnUtc >= inicio && c.CreadoEnUtc < fin)
            .GroupBy(c => c.ClienteId)
            .Select(g => new { ClienteId = g.Key, Cantidad = g.Count() })
            .ToListAsync(cancellationToken))
            .ToDictionary(x => x.ClienteId, x => x.Cantidad);
    }

    private async Task<Dictionary<Guid, int>> ContarVisitasExtranjeroPorClienteAsync(
        IReadOnlyList<Guid> centroIds, IReadOnlyDictionary<Guid, Guid> clientePorCentro,
        DateOnly inicio, DateOnly fin, CancellationToken cancellationToken)
    {
        if (centroIds.Count == 0) return new Dictionary<Guid, int>();

        var visitas = await visitasContext.Visitas
            // FS-11: una Visita cancelada no cuenta, igual que cuando cancelar era borrarla.
            .Where(v => centroIds.Contains(v.CentroId) && !v.EstaCancelada && v.FechaInicio >= inicio && v.FechaInicio <= fin)
            .Select(v => new { v.Id, v.CentroId })
            .ToListAsync(cancellationToken);

        if (visitas.Count == 0) return new Dictionary<Guid, int>();

        var visitaIds = visitas.Select(v => v.Id).ToList();
        var centroPorVisita = visitas.ToDictionary(v => v.Id, v => v.CentroId);

        var filas = await visitasContext.VisitasTrabajadores
            .Where(vt => visitaIds.Contains(vt.VisitaId))
            .Join(trabajadoresContext.Trabajadores, vt => vt.TrabajadorId, t => t.Id, (vt, t) => new { vt.VisitaId, t.Dni })
            .Distinct()
            .ToListAsync(cancellationToken);

        // Trabajadores con NIE, TIE o documento extranjero (no DNI español).
        // Un Dni null (trabajador anonimizado) no tiene tipo que clasificar,
        // así que queda fuera del KPI en vez de forzar un valor.
        return filas
            .Where(f => ValidadorIdentificacion.EsDocumentoDeExtranjero(f.Dni))
            .GroupBy(f => clientePorCentro[centroPorVisita[f.VisitaId]])
            .ToDictionary(g => g.Key, g => g.Select(x => x.Dni).Distinct().Count());
    }

    private async Task<Dictionary<Guid, int>> ContarDocumentosGestionadosPorClienteAsync(
        IReadOnlyList<Guid> centroIds, IReadOnlyDictionary<Guid, Guid> clientePorCentro,
        DateOnly inicioFecha, DateOnly finFecha, DateTime inicio, DateTime fin, CancellationToken cancellationToken)
    {
        if (centroIds.Count == 0) return new Dictionary<Guid, int>();

        // Join (no atribución por diccionario) a propósito: si un mismo Trabajador
        // estuvo asignado a Centros de más de un Cliente dentro del período, su
        // documento cuenta para cada uno de esos Clientes — igual que si se llamara
        // a ObtenerResumenFacturacionQuery por separado para cada Cliente.
        var pares = await (
            from asignacion in CorteDeMesDeNegocio.AsignacionesEnMes(asignacionesContext.Asignaciones, inicioFecha, finFecha)
            where centroIds.Contains(asignacion.CentroId)
            join documento in documentosContext.Documentos
                on asignacion.TrabajadorId equals documento.TrabajadorId
            where documento.CreadoEnUtc >= inicio && documento.CreadoEnUtc < fin
            select new { asignacion.CentroId, DocumentoId = documento.Id })
            .Distinct()
            .ToListAsync(cancellationToken);

        return pares
            .GroupBy(p => clientePorCentro[p.CentroId])
            .ToDictionary(g => g.Key, g => g.Select(x => x.DocumentoId).Distinct().Count());
    }

    private async Task<Dictionary<Guid, int>> ContarTecnicosAsignadosProyectoPorClienteAsync(
        IReadOnlyList<Guid> clienteIds, DateOnly inicio, DateOnly fin, CancellationToken cancellationToken)
    {
        var proyectos = proyectosContext.Proyectos.Where(p => clienteIds.Contains(p.ClienteId));
        return (await (
            from tecnico in CorteDeMesDeNegocio.TecnicosEnMes(proyectos, proyectosContext.ProyectosTecnicos, inicio, fin)
            join proyecto in proyectos on tecnico.ProyectoId equals proyecto.Id
            select new { proyecto.ClienteId, tecnico.TrabajadorId })
            .Distinct()
            .ToListAsync(cancellationToken))
            .GroupBy(x => x.ClienteId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.TrabajadorId).Distinct().Count());
    }

    private async Task<Dictionary<Guid, int>> ContarGestionesProyectoPorClienteAsync(
        IReadOnlyList<Guid> clienteIds, DateTime inicio, DateTime fin, CancellationToken cancellationToken)
    {
        var proyectos = await proyectosContext.Proyectos
            .Where(p => clienteIds.Contains(p.ClienteId) && p.Tipo != TipoProyecto.Evento)
            .Select(p => new { p.Id, p.ClienteId })
            .ToListAsync(cancellationToken);

        if (proyectos.Count == 0) return new Dictionary<Guid, int>();

        var proyectoIds = proyectos.Select(p => p.Id).ToList();
        var clientePorProyecto = proyectos.ToDictionary(p => p.Id, p => p.ClienteId);

        var documentos = await documentosContext.Documentos
            .Where(d => d.ProyectoId != null && proyectoIds.Contains(d.ProyectoId!.Value) && d.CreadoEnUtc >= inicio && d.CreadoEnUtc < fin)
            .Select(d => d.ProyectoId!.Value)
            .ToListAsync(cancellationToken);

        return documentos
            .GroupBy(p => clientePorProyecto[p])
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>Suma de días en memoria (sin agregación en SQL posible: cada Proyecto intersecta el período de forma distinta) tras traer los datos de todos los Clientes en una sola consulta.</summary>
    private async Task<Dictionary<Guid, int>> ContarDiasProyectoAbiertoPorClienteAsync(
        IReadOnlyList<Guid> clienteIds, DateOnly inicio, DateOnly fin, CancellationToken cancellationToken)
    {
        var proyectos = await proyectosContext.Proyectos
            .Where(p => clienteIds.Contains(p.ClienteId) && p.Tipo != TipoProyecto.Evento)
            .Select(p => new { p.ClienteId, p.FechaInicio, p.FechaCierreReal })
            .ToListAsync(cancellationToken);

        var hoy = DiaDeNegocio.Hoy();
        var resultado = new Dictionary<Guid, int>();

        foreach (var proyecto in proyectos)
        {
            var aperturaFin = proyecto.FechaCierreReal ?? hoy;
            var desde = proyecto.FechaInicio > inicio ? proyecto.FechaInicio : inicio;
            var hasta = aperturaFin < fin ? aperturaFin : fin;

            if (hasta < desde) continue;

            var dias = hasta.DayNumber - desde.DayNumber + 1;
            resultado[proyecto.ClienteId] = resultado.GetValueOrDefault(proyecto.ClienteId) + dias;
        }

        return resultado;
    }
}
