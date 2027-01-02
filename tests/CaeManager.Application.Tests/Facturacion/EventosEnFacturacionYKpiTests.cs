using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Facturacion;
using CaeManager.Application.Facturacion.Queries.ObtenerResumenFacturacion;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Facturacion;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;

namespace CaeManager.Application.Tests.Facturacion;

/// <summary>
/// Decisión de producto de 2026-10-15 sobre los Proyectos de tipo Evento: no cuentan para la facturación, así que
/// <see cref="ObtenerResumenFacturacionQuery"/> y la estimación de facturación del catálogo de KPI
/// (<see cref="ObtenerCatalogoKpisQueryHandler"/>) los excluyen de los tres conceptos de Proyecto (técnicos,
/// gestiones y días abiertos). Cada test pone una obra y un evento y exige que solo cuente la obra. Las dos consultas
/// cuentan los técnicos de una obra hasta el mes de su cierre (<see cref="Proyecto.ObraFacturableEnMesQueEmpiezaEl"/>).
/// </summary>
public class EventosEnFacturacionYKpiTests
{
    private const decimal PrecioTecnico = 100m;
    private const decimal PrecioDia = 1m;
    private const decimal PrecioGestion = 1000m;
    private static readonly DateOnly InicioMarzo = new(2026, 3, 1);
    private static readonly DateOnly FinMarzo = new(2026, 3, 31);

    private readonly Empresa _cliente = Empresa.CrearComoCliente("Obras del Sur S.L.", "B12345674", false, null, null);
    private readonly Contextos _contextos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly AsignacionesQueryContextFalso _asignaciones = new();
    private readonly Centro _centro;

    public EventosEnFacturacionYKpiTests()
    {
        _centro = new Centro(_cliente.Id, Guid.NewGuid(), "Sede Sevilla");
        _contextos.ListaEmpresas.Add(_cliente);
        _contextos.Centros.Add(_centro);
    }

    private Proyecto Obra(DateOnly inicio, DateOnly? cierre)
    {
        var obra = Proyecto.Crear(_cliente.Id, _centro.Id, $"Obra {Guid.NewGuid():N}", inicio, null, null);
        if (cierre is { } fecha) obra.Cerrar(fecha);
        _contextos.Proyectos.Add(obra);
        return obra;
    }

    private Proyecto Evento(DateOnly inicio, DateOnly fin, DateOnly? cierre = null)
    {
        var evento = Proyecto.Crear(_cliente.Id, _centro.Id, $"Evento {Guid.NewGuid():N}", inicio, fin, null, TipoProyecto.Evento);
        if (cierre is { } fecha) evento.Cerrar(fecha);
        _contextos.Proyectos.Add(evento);
        return evento;
    }

    private void Tecnico(Proyecto proyecto, DateOnly alta, DateOnly? baja = null, Guid? trabajadorId = null)
    {
        var tecnico = new ProyectoTecnico(proyecto.Id, trabajadorId ?? Guid.NewGuid(), alta);
        if (baja is { } fecha) tecnico.DarDeBaja(fecha);
        _contextos.Tecnicos.Add(tecnico);
    }

    private void Tarifa(ConceptoFacturable concepto, decimal precio) =>
        _contextos.Tarifas.Add(TarifaCliente.Crear(_cliente.Id, concepto, precio, "EUR"));

    private async Task<ResumenFacturacionDto> ResumenAsync(int anyo, int mes, DateTime? existenteHastaUtc = null)
    {
        var handler = new ObtenerResumenFacturacionQueryHandler(
            _asignaciones, _contextos, _contextos, _contextos, _contextos, _contextos, _trabajadores, null!, new AlcanceDatosServiceFalso());
        return (await handler.Handle(new ObtenerResumenFacturacionQuery(_cliente.Id, anyo, mes, existenteHastaUtc), CancellationToken.None))!;
    }

    /// <summary>
    /// Defecto de la serie del Cuadro de dirección: «julio de 2026: 3.963 € de facturación con 0 trabajadores, 0 centros
    /// y 0 gestiones». La facturación valoraba cada mes con las fechas de negocio de los registros (inicio de una
    /// obra, alta de un técnico), que pueden ser anteriores al momento en que se registraron; el resto de la serie
    /// mide por fecha de creación. Un mes anterior a la existencia de los registros salía con importe y sin actividad.
    /// El corte <see cref="ObtenerResumenFacturacionQuery.ExistenteHastaUtc"/> deja fuera lo que aún no existía.
    /// </summary>
    [Fact]
    public async Task Un_mes_anterior_a_la_existencia_de_los_registros_no_se_factura_aunque_sus_fechas_de_negocio_caigan_en_el_mes()
    {
        var obra = Obra(new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 20));
        var tecnico = Trabajador.DeEmpresa(_cliente.Id, "Ana", "Alba", "60005301A");
        _trabajadores.ListaTrabajadores.Add(tecnico);
        Tecnico(obra, new DateOnly(2026, 3, 10), trabajadorId: tecnico.Id);
        Tarifa(ConceptoFacturable.DiaProyectoAbierto, PrecioDia);
        Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, PrecioTecnico);

        var sinCorte = await ResumenAsync(2026, 3);
        var antesDeExistir = await ResumenAsync(2026, 3, new DateTime(2026, 3, 31, 23, 59, 59, DateTimeKind.Utc));
        var despuesDeExistir = await ResumenAsync(2026, 3, DateTime.UtcNow.AddMinutes(1));

        sinCorte.TotalesPorMoneda.Single().Total.Should().Be(11 * PrecioDia + PrecioTecnico, "sin corte, el mes se valora con lo que hay hoy");
        antesDeExistir.TotalesPorMoneda.Sum(t => t.Total).Should().Be(0m, "ni la obra ni el técnico existían a 31 de marzo de 2026");
        Unidades(antesDeExistir, ConceptoFacturable.DiaProyectoAbierto).Should().Be(0);
        Unidades(antesDeExistir, ConceptoFacturable.TecnicoAsignadoProyecto).Should().Be(0);
        despuesDeExistir.TotalesPorMoneda.Single().Total.Should().Be(sinCorte.TotalesPorMoneda.Single().Total, "con el corte después de la creación nada cambia");
    }

    private async Task<decimal> EstimacionDeKpiAsync(DateOnly desde, DateOnly hasta)
    {
        var handler = new ObtenerCatalogoKpisQueryHandler(
            _contextos, null!, null!, _contextos, null!, new AlcanceDatosServiceFalso(), null!, _asignaciones, _contextos, _contextos, null!, null!, null!);
        return await handler.CalcularFacturacionEstimadaAsync(PeriodoKpi.DeFechas(desde, hasta), CancellationToken.None);
    }

    /// <summary>
    /// D-4 (C-12): desde noviembre de 2026 el mes se corta por el día de negocio en Madrid. Un Centro dado de alta el
    /// 31 de octubre a las 23:30 UTC es del 1 de noviembre a las 00:30 en Madrid: cuenta en noviembre, no en octubre.
    /// </summary>
    [Fact]
    public async Task Un_alta_de_centro_de_las_0030_de_Madrid_del_1_de_noviembre_se_factura_en_noviembre()
    {
        typeof(Domain.Common.EntidadBase).GetProperty(nameof(Centro.CreadoEnUtc))!
            .SetValue(_centro, new DateTime(2026, 10, 31, 23, 30, 0, DateTimeKind.Utc));
        Tarifa(ConceptoFacturable.AltaCentro, 10m);

        var octubre = await ResumenAsync(2026, 10);
        var noviembre = await ResumenAsync(2026, 11);

        Unidades(octubre, ConceptoFacturable.AltaCentro).Should().Be(0);
        Unidades(noviembre, ConceptoFacturable.AltaCentro).Should().Be(1);
    }

    /// <summary>
    /// Fija la creación de todos los Documentos a las 23:30 UTC del 31 de octubre de 2026, que en Madrid ya es el
    /// 1 de noviembre, y devuelve ese día de negocio. Producción corta las gestiones por el día de negocio de
    /// Madrid (<see cref="Domain.Common.DiaDeNegocio"/>), así que el periodo del test sale de ahí y nunca de la
    /// fecha UTC. Antes, el test usaba la fecha UTC del reloj real y fallaba cada noche entre las 00:00 y la 01:00
    /// de Madrid; con el instante fijo, derivarlo en UTC fallaría siempre.
    /// </summary>
    private DateOnly GestionesCreadasEnElCambioDeDia()
    {
        var instante = new DateTime(2026, 10, 31, 23, 30, 0, DateTimeKind.Utc);
        var creadoEnUtc = typeof(Domain.Common.EntidadBase).GetProperty(nameof(Documento.CreadoEnUtc))!;
        foreach (var documento in _contextos.Documentos) creadoEnUtc.SetValue(documento, instante);
        return Domain.Common.DiaDeNegocio.De(instante);
    }

    private static int Unidades(ResumenFacturacionDto resumen, ConceptoFacturable concepto) =>
        resumen.Lineas.Single(l => l.Concepto == concepto).Unidades;

    [Fact]
    public async Task El_alta_en_la_medianoche_de_Madrid_pertenece_solo_al_mes_nuevo_desde_el_instante_del_corte()
    {
        var medianoche = new DateTime(2026, 10, 31, 23, 0, 0, DateTimeKind.Utc);
        typeof(Domain.Common.EntidadBase).GetProperty(nameof(Centro.CreadoEnUtc))!.SetValue(_centro, medianoche);
        Tarifa(ConceptoFacturable.AltaCentro, 10m);

        var octubre = await ResumenAsync(2026, 10);
        var antes = await ResumenAsync(2026, 11, medianoche.AddTicks(-1));
        var alCorte = await ResumenAsync(2026, 11, medianoche);

        Unidades(octubre, ConceptoFacturable.AltaCentro).Should().Be(0);
        Unidades(antes, ConceptoFacturable.AltaCentro).Should().Be(0);
        Unidades(alCorte, ConceptoFacturable.AltaCentro).Should().Be(1);
        alCorte.TotalesPorMoneda.Single().Total.Should().Be(10m);
    }

    [Theory]
    [InlineData(-5, 0, 1)]
    [InlineData(30, 35, 1)]
    [InlineData(-5, 35, 31)]
    [InlineData(-5, -2, 0)]
    [InlineData(32, 35, 0)]
    public async Task Los_dias_facturados_de_la_obra_se_limitan_a_marzo_incluidos_sus_extremos(
        int inicioDesdeMarzo, int cierreDesdeMarzo, int dias)
    {
        var obra = Obra(InicioMarzo.AddDays(inicioDesdeMarzo), InicioMarzo.AddDays(cierreDesdeMarzo));
        Tarifa(ConceptoFacturable.DiaProyectoAbierto, PrecioDia);

        var resumen = await ResumenAsync(2026, 3, obra.CreadoEnUtc);

        Unidades(resumen, ConceptoFacturable.DiaProyectoAbierto).Should().Be(dias);
        resumen.TotalesPorMoneda.Single().Total.Should().Be(dias * PrecioDia);
    }

    [Fact]
    public async Task La_facturacion_cuenta_solo_los_tecnicos_de_la_obra_y_no_los_de_un_evento()
    {
        var obra = Obra(new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 20));
        var evento = Evento(new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 8));
        Tecnico(obra, new DateOnly(2026, 3, 10));
        Tecnico(evento, new DateOnly(2026, 3, 5));
        Tecnico(evento, new DateOnly(2026, 3, 6));
        Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, PrecioTecnico);

        var resumen = await ResumenAsync(2026, 3);

        Unidades(resumen, ConceptoFacturable.TecnicoAsignadoProyecto).Should().Be(1, "solo el técnico de la obra; los dos del evento no se facturan");
        resumen.TotalesPorMoneda.Single().Total.Should().Be(PrecioTecnico);
    }

    [Fact]
    public async Task La_facturacion_cuenta_los_dias_de_la_obra_y_ninguno_del_evento()
    {
        Obra(new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 20));
        Evento(new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 8));
        Tarifa(ConceptoFacturable.DiaProyectoAbierto, PrecioDia);

        var resumen = await ResumenAsync(2026, 3);

        Unidades(resumen, ConceptoFacturable.DiaProyectoAbierto).Should().Be(11, "del 10 al 20 inclusive, solo la obra; el evento (4 días) no se factura");
    }

    [Fact]
    public async Task La_facturacion_cuenta_las_gestiones_de_la_obra_y_no_las_del_evento()
    {
        var obra = Obra(new DateOnly(2026, 3, 10), null);
        var evento = Evento(new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 8));
        var tipo = Guid.NewGuid();
        _contextos.Documentos.Add(Documento.DeProyecto(obra.Id, tipo, new DateOnly(2026, 3, 11), VigenciaDocumento.NoCaduca));
        _contextos.Documentos.Add(Documento.DeProyecto(evento.Id, tipo, new DateOnly(2026, 3, 6), VigenciaDocumento.NoCaduca));
        _contextos.Documentos.Add(Documento.DeProyecto(evento.Id, tipo, new DateOnly(2026, 3, 7), VigenciaDocumento.NoCaduca));
        Tarifa(ConceptoFacturable.GestionProyectoRealizada, PrecioGestion);
        var dia = GestionesCreadasEnElCambioDeDia();

        var resumen = await ResumenAsync(dia.Year, dia.Month);

        Unidades(resumen, ConceptoFacturable.GestionProyectoRealizada).Should().Be(1, "solo el documento de la obra");
    }

    [Fact]
    public async Task La_estimacion_de_KPI_no_suma_los_dias_del_evento_ni_aunque_este_cerrado_tarde()
    {
        Evento(new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 8), cierre: new DateOnly(2026, 3, 25));
        Obra(new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 20));
        Tarifa(ConceptoFacturable.DiaProyectoAbierto, PrecioDia);

        var estimacion = await EstimacionDeKpiAsync(InicioMarzo, FinMarzo);

        estimacion.Should().Be(11 * PrecioDia, "solo los 11 días de la obra; ningún importe de evento entra en la estimación");
    }

    [Fact]
    public async Task La_estimacion_de_KPI_no_suma_los_tecnicos_del_evento()
    {
        var obra = Obra(new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 20));
        var evento = Evento(new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 8));
        Tecnico(obra, new DateOnly(2026, 3, 10));
        Tecnico(evento, new DateOnly(2026, 3, 5));
        Tecnico(evento, new DateOnly(2026, 3, 6));
        Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, PrecioTecnico);

        (await EstimacionDeKpiAsync(InicioMarzo, FinMarzo)).Should().Be(PrecioTecnico, "solo el técnico de la obra");
    }

    [Fact]
    public async Task La_estimacion_de_KPI_no_suma_las_gestiones_del_evento()
    {
        var obra = Obra(new DateOnly(2026, 3, 10), null);
        var evento = Evento(new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 8));
        var tipo = Guid.NewGuid();
        _contextos.Documentos.Add(Documento.DeProyecto(obra.Id, tipo, new DateOnly(2026, 3, 11), VigenciaDocumento.NoCaduca));
        _contextos.Documentos.Add(Documento.DeProyecto(evento.Id, tipo, new DateOnly(2026, 3, 6), VigenciaDocumento.NoCaduca));
        Tarifa(ConceptoFacturable.GestionProyectoRealizada, PrecioGestion);
        var dia = GestionesCreadasEnElCambioDeDia();

        (await EstimacionDeKpiAsync(dia, dia)).Should().Be(PrecioGestion, "solo el documento de la obra");
    }

    [Fact]
    public async Task La_estimacion_de_KPI_cuenta_una_sola_vez_al_tecnico_que_esta_en_dos_obras()
    {
        var obraA = Obra(new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 20));
        var obraB = Obra(new DateOnly(2026, 3, 12), new DateOnly(2026, 3, 22));
        var trabajador = Guid.NewGuid();
        Tecnico(obraA, new DateOnly(2026, 3, 10), trabajadorId: trabajador);
        Tecnico(obraB, new DateOnly(2026, 3, 12), trabajadorId: trabajador);
        Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, PrecioTecnico);

        (await EstimacionDeKpiAsync(InicioMarzo, FinMarzo)).Should().Be(PrecioTecnico, "técnicos únicos por cliente");
    }

    [Fact]
    public async Task Los_tecnicos_de_una_obra_abierta_cuentan_todos_los_meses()
    {
        Tecnico(Obra(new DateOnly(2026, 2, 10), null), new DateOnly(2026, 2, 10));

        await ExigirTecnicosPorMesAsync(febrero: 1, marzo: 1, abril: 1);
    }

    /// <summary>Cerrar la obra no da de baja a sus técnicos: lo que deja de contarlos es la fecha de cierre.</summary>
    [Fact]
    public async Task Los_tecnicos_sin_baja_de_una_obra_cerrada_cuentan_hasta_el_mes_del_cierre()
    {
        var obra = Obra(new DateOnly(2026, 2, 10), new DateOnly(2026, 3, 1));
        Tecnico(obra, new DateOnly(2026, 2, 10));
        Tecnico(obra, new DateOnly(2026, 2, 12));

        await ExigirTecnicosPorMesAsync(febrero: 2, marzo: 2, abril: 0);
    }

    [Fact]
    public async Task Una_baja_anterior_al_cierre_de_la_obra_sigue_mandando()
    {
        var obra = Obra(new DateOnly(2026, 2, 10), new DateOnly(2026, 3, 31));
        Tecnico(obra, new DateOnly(2026, 2, 10), baja: new DateOnly(2026, 2, 28));
        Tecnico(obra, new DateOnly(2026, 2, 10));

        await ExigirTecnicosPorMesAsync(febrero: 2, marzo: 1, abril: 0);
    }

    [Fact]
    public async Task Los_tecnicos_de_una_obra_reabierta_vuelven_a_contar()
    {
        var obra = Obra(new DateOnly(2026, 2, 10), new DateOnly(2026, 2, 20));
        Tecnico(obra, new DateOnly(2026, 2, 10));
        await ExigirTecnicosPorMesAsync(febrero: 1, marzo: 0, abril: 0);

        obra.Reabrir(new DateOnly(2026, 3, 1));

        await ExigirTecnicosPorMesAsync(febrero: 1, marzo: 1, abril: 1);
    }

    [Fact]
    public async Task Un_tecnico_de_una_obra_cerrada_sigue_contando_por_otra_abierta_del_mismo_Cliente_empresarial()
    {
        var trabajador = Guid.NewGuid();
        Tecnico(Obra(new DateOnly(2026, 2, 10), new DateOnly(2026, 2, 20)), new DateOnly(2026, 2, 10), trabajadorId: trabajador);
        Tecnico(Obra(new DateOnly(2026, 2, 1), null), new DateOnly(2026, 2, 1), trabajadorId: trabajador);

        await ExigirTecnicosPorMesAsync(febrero: 1, marzo: 1, abril: 1);
    }

    /// <summary>
    /// Decisión de Chris de 2026-12-26: la baja es el primer día que ya no se está, así que con la del día 1 no se factura ese
    /// mes. Vale desde enero de 2027; los meses anteriores se siguen viendo como se vieron.
    /// </summary>
    [Theory]
    [InlineData(2026, 12, 1, 1)]
    [InlineData(2027, 1, 1, 0)]
    [InlineData(2027, 1, 2, 1)]
    [InlineData(2027, 2, 1, 0)]
    public async Task Quien_se_da_de_baja_el_dia_1_no_se_factura_ese_mes(int anyo, int mes, int dia, int unidades)
    {
        var baja = new DateOnly(anyo, mes, dia);
        var asignacion = new Asignacion(Guid.NewGuid(), _centro.Id, new DateOnly(2026, 11, 5));
        asignacion.DarDeBaja(baja);
        _asignaciones.ListaAsignaciones.Add(asignacion);
        Tecnico(Obra(new DateOnly(2026, 11, 5), null), new DateOnly(2026, 11, 5), baja);
        var documento = Documento.DeTrabajador(asignacion.TrabajadorId, Guid.NewGuid(), new DateOnly(2026, 11, 6), VigenciaDocumento.NoCaduca);
        typeof(Domain.Common.EntidadBase).GetProperty(nameof(Documento.CreadoEnUtc))!.SetValue(documento, new DateTime(anyo, mes, 15, 12, 0, 0, DateTimeKind.Utc));
        _contextos.Documentos.Add(documento);

        await ExigirTrabajadorDocumentoYTecnicoAsync(anyo, mes, unidades);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Quien_vuelve_en_el_mismo_mes_en_que_se_dio_de_baja_se_factura_una_vez(bool conOtraAlta)
    {
        var trabajador = Guid.NewGuid();
        var obra = Obra(new DateOnly(2026, 11, 5), null);
        var asignacion = new Asignacion(trabajador, _centro.Id, new DateOnly(2026, 11, 5));
        asignacion.DarDeBaja(new DateOnly(2027, 1, 1));
        _asignaciones.ListaAsignaciones.Add(asignacion);
        Tecnico(obra, new DateOnly(2026, 11, 5), new DateOnly(2027, 1, 1), trabajador);
        Tecnico(obra, new DateOnly(2027, 1, 20), trabajadorId: trabajador);
        if (conOtraAlta) _asignaciones.ListaAsignaciones.Add(new Asignacion(trabajador, _centro.Id, new DateOnly(2027, 1, 20)));
        else asignacion.ReactivarAlta();
        var documento = Documento.DeTrabajador(trabajador, Guid.NewGuid(), new DateOnly(2026, 11, 6), VigenciaDocumento.NoCaduca);
        typeof(Domain.Common.EntidadBase).GetProperty(nameof(Documento.CreadoEnUtc))!.SetValue(documento, new DateTime(2027, 1, 15, 12, 0, 0, DateTimeKind.Utc));
        _contextos.Documentos.Add(documento);

        await ExigirTrabajadorDocumentoYTecnicoAsync(2027, 1, 1);
    }

    /// <summary>
    /// La fecha de cierre de una obra es su último día abierto: ese día se cobra, y quien estaba en ella también. Solo la baja
    /// pedida para el técnico es el primer día que ya no está.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task El_cierre_de_una_obra_el_dia_1_factura_a_quien_seguia_en_ella(bool seguia, int tecnicos)
    {
        var cierre = new DateOnly(2027, 2, 1);
        var obra = Obra(new DateOnly(2026, 11, 5), cierre);
        Tecnico(obra, new DateOnly(2026, 11, 5), seguia ? null : cierre);
        _contextos.Tecnicos[^1].DarDeBajaPorCierre(cierre, MotivoBajaProyectoTecnico.CierreDelProyecto);
        Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, 10m);

        Unidades(await ResumenAsync(2027, 2), ConceptoFacturable.TecnicoAsignadoProyecto).Should().Be(tecnicos);
        (await EstimacionDeKpiAsync(cierre, new DateOnly(2027, 2, 28))).Should().Be(tecnicos * 10m);
        Unidades(await ResumenAsync(2027, 3), ConceptoFacturable.TecnicoAsignadoProyecto).Should().Be(0);
    }

    /// <summary>
    /// Desde enero de 2027 el alta y la baja del mismo día nunca se cobran, incluso si la baja se debe al cierre de la obra.
    /// </summary>
    [Theory]
    [InlineData(2027, 1, 20, 5, MotivoBajaProyectoTecnico.Desasignado, 0)]
    [InlineData(2027, 1, 20, 20, MotivoBajaProyectoTecnico.Desasignado, 0)]
    [InlineData(2027, 1, 20, 21, MotivoBajaProyectoTecnico.Desasignado, 1)]
    [InlineData(2027, 1, 20, 20, MotivoBajaProyectoTecnico.CierreDelProyecto, 0)]
    [InlineData(2027, 1, 20, 21, MotivoBajaProyectoTecnico.CierreDelProyecto, 1)]
    [InlineData(2027, 1, 1, 1, MotivoBajaProyectoTecnico.Desasignado, 0)] // la regla del día 1
    [InlineData(2027, 1, 1, 1, MotivoBajaProyectoTecnico.CierreDelProyecto, 0)]
    [InlineData(2026, 12, 20, 20, MotivoBajaProyectoTecnico.CierreDelProyecto, 1)]
    [InlineData(2026, 12, 20, 5, MotivoBajaProyectoTecnico.Desasignado, 1)]
    [InlineData(2026, 12, 20, 20, MotivoBajaProyectoTecnico.Desasignado, 1)]
    public async Task El_tecnico_se_factura_segun_los_dias_en_obra_y_el_motivo_de_baja(
        int anyo, int mes, int diaDeAlta, int diaDeBaja, MotivoBajaProyectoTecnico motivo, int unidades)
    {
        var inicio = new DateOnly(anyo, mes, 1);
        var baja = new DateOnly(anyo, mes, diaDeBaja);
        var obra = Obra(new DateOnly(2026, 11, 5), motivo == MotivoBajaProyectoTecnico.CierreDelProyecto ? baja : null);
        Tecnico(obra, new DateOnly(anyo, mes, diaDeAlta));
        var tecnico = _contextos.Tecnicos[^1];
        if (motivo == MotivoBajaProyectoTecnico.CierreDelProyecto) tecnico.DarDeBajaPorCierre(baja, motivo);
        else if (baja < tecnico.FechaAlta) tecnico.DarDeBajaPorEliminacion(baja);
        else tecnico.DarDeBaja(baja);
        Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, 10m);

        Unidades(await ResumenAsync(anyo, mes), ConceptoFacturable.TecnicoAsignadoProyecto).Should().Be(unidades);
        (await EstimacionDeKpiAsync(inicio, inicio.AddMonths(1).AddDays(-1))).Should().Be(unidades * 10m);
    }

    /// <summary>
    /// Todas las combinaciones de alta, baja, motivo y cierre de la obra alrededor de enero de 2027, contra la regla escrita día a
    /// día. Desde enero solo las Asignaciones a Centros conservan la excepción de entrar y salir el mismo día después del día 1.
    /// La factura y la estimación dan lo mismo.
    /// </summary>
    [Theory]
    [InlineData(2026, 12)]
    [InlineData(2027, 1)]
    [InlineData(2027, 2)]
    public async Task La_factura_y_la_estimacion_cuentan_a_quien_estuvo_algun_dia_del_mes(int anyo, int mes)
    {
        DateOnly[] dias = [new(2026, 12, 1), new(2026, 12, 20), new(2026, 12, 31), new(2027, 1, 1), new(2027, 1, 2), new(2027, 1, 20), new(2027, 1, 31), new(2027, 2, 1), new(2027, 2, 10)];
        DateOnly?[] finales = [null, .. dias];
        var inicio = new DateOnly(anyo, mes, 1);
        var fin = inicio.AddMonths(1).AddDays(-1);
        var asignadosEsperados = new HashSet<Guid>();
        var tecnicosEsperados = new HashSet<Guid>();

        foreach (var alta in dias)
        {
            foreach (var baja in finales.Where(b => b is null || b >= alta))
            {
                var asignacion = new Asignacion(Guid.NewGuid(), _centro.Id, alta);
                if (baja is { } fecha) asignacion.DarDeBaja(fecha);
                _asignaciones.ListaAsignaciones.Add(asignacion);
                if (Cuenta(alta, dia => baja is null || dia < baja, baja)
                    || (baja == alta && alta > inicio && alta <= fin))
                    asignadosEsperados.Add(asignacion.TrabajadorId);

                foreach (var cierre in finales)
                    Probar(alta, cierre, baja, MotivoBajaProyectoTecnico.Desasignado);
            }

            foreach (var cierre in dias)
                Probar(alta, cierre, cierre < alta ? alta : cierre, MotivoBajaProyectoTecnico.CierreDelProyecto);
        }

        CorteDeMesDeNegocio.AsignacionesEnMes(_asignaciones.ListaAsignaciones.AsQueryable(), inicio, fin)
            .Select(a => a.TrabajadorId).Should().BeEquivalentTo(asignadosEsperados);
        CorteDeMesDeNegocio.TecnicosEnMes(_contextos.Proyectos.AsQueryable(), _contextos.Tecnicos.AsQueryable(), inicio, fin)
            .Select(t => t.TrabajadorId).Should().BeEquivalentTo(tecnicosEsperados);
        await ExigirUnidadesAsync(ConceptoFacturable.TrabajadorActivo, asignadosEsperados.Count);
        await ExigirUnidadesAsync(ConceptoFacturable.TecnicoAsignadoProyecto, tecnicosEsperados.Count);

        void Probar(DateOnly alta, DateOnly? cierre, DateOnly? baja, MotivoBajaProyectoTecnico motivo)
        {
            var trabajador = Guid.NewGuid();
            Tecnico(Obra(new DateOnly(2026, 11, 5), cierre), alta, trabajadorId: trabajador);
            if (baja is { } fecha) _contextos.Tecnicos[^1].DarDeBaja(fecha, motivo);
            var hastaLaBaja = motivo == MotivoBajaProyectoTecnico.CierreDelProyecto;
            if ((cierre is null || cierre >= inicio)
                && (anyo < 2027 || alta != baja)
                && Cuenta(alta, dia => (baja is null || dia < baja || (hastaLaBaja && dia == baja)) && (cierre is null || dia <= cierre), baja))
                tecnicosEsperados.Add(trabajador);
        }

        bool Cuenta(DateOnly alta, Func<DateOnly, bool> seguia, DateOnly? baja) => anyo < 2027
            ? alta <= fin && (baja is null || baja >= inicio)
            : Enumerable.Range(0, fin.Day).Select(inicio.AddDays).Any(dia => dia >= alta && seguia(dia));

        async Task ExigirUnidadesAsync(ConceptoFacturable concepto, int unidades)
        {
            unidades.Should().BePositive();
            _contextos.Tarifas.Clear();
            Tarifa(concepto, 10m);
            Unidades(await ResumenAsync(anyo, mes), concepto).Should().Be(unidades, "resumen, {0}", concepto);
            (await EstimacionDeKpiAsync(inicio, fin)).Should().Be(unidades * 10m, "estimación, {0}", concepto);
        }
    }

    /// <summary>Cancelar el alta futura solo cambia el cobro del técnico desde enero de 2027.</summary>
    [Theory]
    [InlineData(2026, 12, 1)]
    [InlineData(2027, 1, 0)]
    public async Task Cancelar_el_alta_futura_conserva_el_cobro_del_trabajador_y_del_documento(int anyo, int mes, int tecnicos)
    {
        var alta = new DateOnly(anyo, mes, 20);
        var asignacion = new Asignacion(Guid.NewGuid(), _centro.Id, alta);
        asignacion.CerrarPorAmbitoEliminado(new DateOnly(anyo, mes, 5));
        _asignaciones.ListaAsignaciones.Add(asignacion);
        Tecnico(Obra(new DateOnly(2026, 11, 5), null), alta);
        _contextos.Tecnicos[^1].DarDeBajaPorEliminacion(new DateOnly(anyo, mes, 5));
        var documento = Documento.DeTrabajador(asignacion.TrabajadorId, Guid.NewGuid(), new DateOnly(2026, 11, 6), VigenciaDocumento.NoCaduca);
        typeof(Domain.Common.EntidadBase).GetProperty(nameof(Documento.CreadoEnUtc))!.SetValue(documento, new DateTime(anyo, mes, 15, 12, 0, 0, DateTimeKind.Utc));
        _contextos.Documentos.Add(documento);

        await ExigirTrabajadorDocumentoYTecnicoAsync(anyo, mes, 1, tecnicos);
    }

    [Theory]
    [InlineData(2026, 12, 31, 1)]
    [InlineData(2027, 1, 1, 0)]
    [InlineData(2027, 1, 20, 0)]
    [InlineData(2027, 1, 31, 0)]
    public async Task Reabrir_sin_reactivar_al_tecnico_conserva_el_cobro_del_alta_del_dia_del_cierre(
        int anyo, int mes, int dia, int unidades)
    {
        var inicio = new DateOnly(anyo, mes, 1);
        var cierre = new DateOnly(anyo, mes, dia);
        var obra = Obra(new DateOnly(2026, 11, 5), cierre);
        Tecnico(obra, cierre);
        var tecnico = _contextos.Tecnicos[^1];
        tecnico.DarDeBajaPorCierre(cierre, MotivoBajaProyectoTecnico.CierreDelProyecto);
        Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, PrecioTecnico);

        await ComprobarMesAsync(inicio, unidades);
        obra.Reabrir(cierre.AddMonths(1));
        tecnico.DeshacerBajaPorCierre(puedeVolver: false, cierre);
        await ComprobarMesAsync(inicio, unidades);
        await ComprobarMesAsync(inicio.AddMonths(1), 0);

        async Task ComprobarMesAsync(DateOnly desde, int esperadas)
        {
            Unidades(await ResumenAsync(desde.Year, desde.Month), ConceptoFacturable.TecnicoAsignadoProyecto)
                .Should().Be(esperadas);
            (await EstimacionDeKpiAsync(desde, desde.AddMonths(1).AddDays(-1))).Should().Be(esperadas * PrecioTecnico);
        }
    }

    /// <summary>Reabrir la obra no cambia lo que se factura del mes en que se cerró, tampoco por quien ya no puede volver a ella.</summary>
    [Theory]
    [InlineData(2026, 12, 1)]
    [InlineData(2027, 1, 31)]
    [InlineData(2027, 2, 1)]
    public async Task Reabrir_una_obra_no_cambia_el_mes_de_su_cierre_para_quien_no_puede_volver(int anyo, int mes, int dia)
    {
        var cierre = new DateOnly(anyo, mes, dia);
        var inicio = new DateOnly(anyo, mes, 1);
        var obra = Obra(new DateOnly(2026, 11, 5), cierre);
        Tecnico(obra, new DateOnly(2026, 11, 5));
        _contextos.Tecnicos[^1].DarDeBajaPorCierre(cierre, MotivoBajaProyectoTecnico.CierreDelProyecto);
        Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, 10m);
        Unidades(await ResumenAsync(anyo, mes), ConceptoFacturable.TecnicoAsignadoProyecto).Should().Be(1, "precondición: estuvo hasta el cierre");

        obra.Reabrir(cierre.AddMonths(1));
        _contextos.Tecnicos[^1].DeshacerBajaPorCierre(puedeVolver: false, cierre);

        Unidades(await ResumenAsync(anyo, mes), ConceptoFacturable.TecnicoAsignadoProyecto).Should().Be(1);
        (await EstimacionDeKpiAsync(inicio, inicio.AddMonths(1).AddDays(-1))).Should().Be(10m);
        var siguiente = inicio.AddMonths(1);
        Unidades(await ResumenAsync(siguiente.Year, siguiente.Month), ConceptoFacturable.TecnicoAsignadoProyecto).Should().Be(0);
        (await EstimacionDeKpiAsync(siguiente, siguiente.AddMonths(1).AddDays(-1))).Should().Be(0m);
    }

    /// <summary>De las bajas anteriores a la columna no consta el motivo: se leen como una desasignación.</summary>
    [Fact]
    public async Task Una_baja_sin_motivo_el_dia_1_no_se_factura_ese_mes()
    {
        Tecnico(Obra(new DateOnly(2026, 11, 5), null), new DateOnly(2026, 11, 5), new DateOnly(2027, 2, 1));
        typeof(ProyectoTecnico).GetProperty(nameof(ProyectoTecnico.MotivoBaja))!.SetValue(_contextos.Tecnicos[^1], null);
        Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, 10m);

        Unidades(await ResumenAsync(2027, 2), ConceptoFacturable.TecnicoAsignadoProyecto).Should().Be(0);
        (await EstimacionDeKpiAsync(new DateOnly(2027, 2, 1), new DateOnly(2027, 2, 28))).Should().Be(0m);
    }

    [Fact]
    public async Task Tres_entregas_especificas_del_mismo_tipo_y_Trabajador_se_facturan_por_separado()
    {
        var trabajador = Guid.NewGuid();
        var tipo = Guid.NewGuid();
        var inicio = new DateOnly(2027, 1, 1);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(trabajador, _centro.Id, inicio));
        Tarifa(ConceptoFacturable.DocumentoGestionado, 10m);
        var tenant = Guid.NewGuid();
        DestinatarioDocumento[] destinos = [new(tenant, Guid.NewGuid()), new(tenant, Guid.NewGuid()), new(Guid.NewGuid())];
        foreach (var destino in destinos)
        {
            var entrega = Documento.DeTrabajador(trabajador, tipo, new DateOnly(2026, 11, 6), VigenciaDocumento.NoCaduca, destinatario: destino);
            typeof(Domain.Common.EntidadBase).GetProperty(nameof(Documento.CreadoEnUtc))!.SetValue(entrega,
                new DateTime(2027, 1, 15, 12, 0, 0, DateTimeKind.Utc));
            _contextos.Documentos.Add(entrega);
        }

        Unidades(await ResumenAsync(2027, 1), ConceptoFacturable.DocumentoGestionado).Should().Be(3);
        (await EstimacionDeKpiAsync(inicio, new DateOnly(2027, 1, 31))).Should().Be(30m);
    }

    /// <summary>Los tres conceptos que dependen de una baja, en las dos consultas que los cuentan.</summary>
    private async Task ExigirTrabajadorDocumentoYTecnicoAsync(int anyo, int mes, int unidades, int? tecnicos = null)
    {
        ConceptoFacturable[] conceptos = [ConceptoFacturable.TrabajadorActivo, ConceptoFacturable.DocumentoGestionado, ConceptoFacturable.TecnicoAsignadoProyecto];
        var inicio = new DateOnly(anyo, mes, 1);
        foreach (var concepto in conceptos)
        {
            _contextos.Tarifas.Clear();
            Tarifa(concepto, 10m);
            var esperadas = concepto == ConceptoFacturable.TecnicoAsignadoProyecto ? tecnicos ?? unidades : unidades;
            Unidades(await ResumenAsync(anyo, mes), concepto).Should().Be(esperadas, "resumen, {0}", concepto);
            (await EstimacionDeKpiAsync(inicio, inicio.AddMonths(1).AddDays(-1))).Should().Be(esperadas * 10m, "estimación, {0}", concepto);
        }
    }

    /// <summary>
    /// Exige los técnicos de febrero, marzo y abril de 2026 en las dos consultas que los cuentan, y que el trimestre de
    /// la estimación sea la suma de sus tres meses.
    /// </summary>
    private async Task ExigirTecnicosPorMesAsync(int febrero, int marzo, int abril)
    {
        if (_contextos.Tarifas.Count == 0) Tarifa(ConceptoFacturable.TecnicoAsignadoProyecto, PrecioTecnico);
        int[] esperados = [febrero, marzo, abril];
        var resumen = new List<int>();
        var estimacion = new List<decimal>();
        foreach (var mes in new[] { 2, 3, 4 })
        {
            var inicio = new DateOnly(2026, mes, 1);
            resumen.Add(Unidades(await ResumenAsync(2026, mes), ConceptoFacturable.TecnicoAsignadoProyecto));
            estimacion.Add(await EstimacionDeKpiAsync(inicio, inicio.AddMonths(1).AddDays(-1)));
        }

        resumen.Should().Equal(esperados, "resumen de facturación de febrero, marzo y abril");
        estimacion.Should().Equal(esperados.Select(n => n * PrecioTecnico), "facturación estimada de febrero, marzo y abril");
        (await EstimacionDeKpiAsync(new DateOnly(2026, 2, 1), new DateOnly(2026, 4, 30)))
            .Should().Be(esperados.Sum() * PrecioTecnico, "la estimación de un periodo suma sus meses");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Las_queries_directas_solo_devuelven_importes_del_Cliente_empresarial_visible(bool visible, bool carteraVacia)
    {
        Tarifa(ConceptoFacturable.AltaCentro, 25m);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: visible ? [_cliente.Id] : carteraVacia ? [] : [Guid.NewGuid()]);
        var resumenHandler = new ObtenerResumenFacturacionQueryHandler(
            null!, _contextos, _contextos, _contextos, _contextos, _contextos, _trabajadores, null!, alcance);
        var tarifasHandler = new CaeManager.Application.Facturacion.Queries.ObtenerTarifasCliente.ObtenerTarifasClienteQueryHandler(
            _contextos, _contextos, alcance);

        var resumen = await resumenHandler.Handle(new ObtenerResumenFacturacionQuery(_cliente.Id, 2026, 3), default);
        var tarifas = await tarifasHandler.Handle(
            new CaeManager.Application.Facturacion.Queries.ObtenerTarifasCliente.ObtenerTarifasClienteQuery(_cliente.Id), default);

        if (visible)
        {
            resumen.Should().NotBeNull();
            resumen!.Lineas.Should().ContainSingle().Which.PrecioUnitario.Should().Be(25m);
            tarifas.Should().ContainSingle().Which.PrecioUnitario.Should().Be(25m);
        }
        else
        {
            resumen.Should().BeNull();
            tarifas.Should().BeEmpty();
        }
    }

    private sealed class Contextos :
        IEmpresasQueryContext, ICentrosQueryContext, IFacturacionQueryContext, IProyectosQueryContext, IDocumentosQueryContext
    {
        public List<Empresa> ListaEmpresas { get; } = [];
        public List<Centro> Centros { get; } = [];
        public List<TarifaCliente> Tarifas { get; } = [];
        public List<Proyecto> Proyectos { get; } = [];
        public List<ProyectoTecnico> Tecnicos { get; } = [];
        public List<Documento> Documentos { get; } = [];

        IQueryable<Empresa> IEmpresasQueryContext.Empresas => new TestAsyncQueryable<Empresa>(ListaEmpresas.AsQueryable());
        IQueryable<Centro> ICentrosQueryContext.Centros => new TestAsyncQueryable<Centro>(Centros.AsQueryable());
        IQueryable<TarifaCliente> IFacturacionQueryContext.TarifasCliente => new TestAsyncQueryable<TarifaCliente>(Tarifas.AsQueryable());
        IQueryable<Proyecto> IProyectosQueryContext.Proyectos => new TestAsyncQueryable<Proyecto>(Proyectos.AsQueryable());
        IQueryable<ProyectoTecnico> IProyectosQueryContext.ProyectosTecnicos => new TestAsyncQueryable<ProyectoTecnico>(Tecnicos.AsQueryable());
        IQueryable<Documento> IDocumentosQueryContext.Documentos => new TestAsyncQueryable<Documento>(Documentos.AsQueryable());
        Task<bool> IDocumentosQueryContext.ExisteDocumentoReservadoAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Documentos.Any(d => d.Id == id));

        IQueryable<CentroAlias> ICentrosQueryContext.CentrosAlias => throw new NotSupportedException();
        IQueryable<CredencialAccesoEmpresa> IEmpresasQueryContext.CredencialesAccesoEmpresa => throw new NotSupportedException();
        IQueryable<PlataformaCaeClienteEmpresarial> IEmpresasQueryContext.PlataformasCaeClienteEmpresarial => throw new NotSupportedException();
        IQueryable<AccesoPlataformaCaeEmpresa> IEmpresasQueryContext.AccesosPlataformaCaeEmpresa => throw new NotSupportedException();
        IQueryable<DelegacionEmpresa> IEmpresasQueryContext.DelegacionesEmpresa => throw new NotSupportedException();
        IQueryable<OficioEmpresa> IEmpresasQueryContext.OficiosEmpresa => throw new NotSupportedException();
        IQueryable<RelacionEmpresarial> IEmpresasQueryContext.RelacionesEmpresariales => throw new NotSupportedException();
        IQueryable<CanalGestionDocumental> ICentrosQueryContext.CanalesGestionDocumental => throw new NotSupportedException();
        IQueryable<RevisionIaDocumento> IDocumentosQueryContext.RevisionesIaDocumento => throw new NotSupportedException();
        IQueryable<AprobacionDocumento> IDocumentosQueryContext.AprobacionesDocumento => throw new NotSupportedException();
        IQueryable<VerificacionDocumentoOficial> IDocumentosQueryContext.VerificacionesDocumentoOficial => throw new NotSupportedException();
        IQueryable<FirmaDigitalDocumento> IDocumentosQueryContext.FirmasDigitalesDocumento => throw new NotSupportedException();
        IQueryable<FirmaEnCampoDocumento> IDocumentosQueryContext.FirmasEnCampoDocumento => throw new NotSupportedException();
        IQueryable<FirmaGuardadaUsuario> IDocumentosQueryContext.FirmasGuardadasUsuario => throw new NotSupportedException();
        IQueryable<SelloEmpresa> IDocumentosQueryContext.SellosEmpresa => throw new NotSupportedException();
        IQueryable<AcreditacionDocumentoPlataforma> IDocumentosQueryContext.AcreditacionesDocumentoPlataforma => throw new NotSupportedException();
        IQueryable<RechazoAcreditacionDocumentoPlataforma> IDocumentosQueryContext.RechazosAcreditacionDocumentoPlataforma => throw new NotSupportedException();
        IQueryable<CambioEstadoAcreditacionPlataforma> IDocumentosQueryContext.CambiosEstadoAcreditacionPlataforma => throw new NotSupportedException();
    }
}
