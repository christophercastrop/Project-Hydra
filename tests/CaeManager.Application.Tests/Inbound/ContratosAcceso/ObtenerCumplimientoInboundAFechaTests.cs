using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public sealed class ObtenerCumplimientoInboundAFechaTests
{
    [Fact]
    public async Task El_expediente_separa_la_observacion_del_veredicto_y_no_anticipa_la_materializacion_tras_medianoche()
    {
        var hoy = DiaDeNegocio.Hoy();
        var ayer = hoy.AddDays(-1);
        var tec = Guid.NewGuid();
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ayer, null, null);
        contrato.VincularTenantContratista(tec);
        var participacion = contrato.Participaciones.Single();
        var tipos = new TiposDocumentoQueryContextFalso();
        var tipo = new TipoDocumento("Licencia", null, false, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        tipos.ListaTiposDocumento.Add(tipo);
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, tipo.Id);
        var previo = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, ayer)!;
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.SinDocumentoValidado),
            null, ayer)!;
        var retirada = estado.Aplicar(null, null, null, hoy.AddDays(1))!;
        // La revisión mayor corrige el día de hoy. La retirada de mañana sigue teniendo efecto.
        var correccion = estado.Aplicar(nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.Vencido), ayer, hoy)!;
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var historial = new Historial(contrato, (estado, previo), (estado, retirada), (estado, correccion), (estado, cambio));
        var autor = Guid.NewGuid();
        var exportador = Guid.NewGuid();
        var medianoche = DiaDeNegocio.InicioEnUtc(hoy);
        var datos = new DatosExpediente();
        VeredictoInbound Agregar(Guid origen, DateTime instante)
        {
            var documento = Guid.NewGuid();
            var objeto = new VeredictoInbound.Objeto(contrato.Id, origen, documento, new string('b', 64), tipo.Id, ayer, null);
            var acto = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, autor, instante);
            var evidencia = EvidenciaInbound.Registrar(new(contrato.Id, origen, documento, Guid.NewGuid()), tipo.Id,
                new(null, "Empresa de prueba", null), ayer, null, false, null,
                new("privado.pdf", new string('b', 64)), autor, instante.AddSeconds(12));
            acto.Materializar(evidencia.Id, instante.AddSeconds(12));
            datos.Actos.Add(acto);
            datos.Evidencias.Add(evidencia);
            return acto;
        }

        var propio = Agregar(tec, medianoche.AddSeconds(-5));
        Agregar(Guid.NewGuid(), medianoche.AddHours(-2));
        Agregar(tec, medianoche.AddDays(-2));
        var registro = new RegistroExportacionFalso();
        var handler = new PrepararExpedienteInspeccionInboundQueryHandler(new AutorizacionInboundQuePermite(),
            new AlcancePorAsignacionDeCartera(true, true, contrato.ClienteEmpresarialId, contrato.CentroId),
            new InvalidadorAlcanceInerte(), contratos, historial, tipos, datos, datos, new CurrentUserServiceFalso(exportador),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(exportador)), datos, registro, new RelojFijo(hoy.AddDays(1)));
        var consulta = new PrepararExpedienteInspeccionInboundQuery(contrato.Id, participacion.Id, null, ayer);
        var anterior = await handler.Handle(consulta, default);
        anterior!.VeredictosMaterializados.Should().BeEmpty();
        anterior.EstadosObservados.Single().Estado.Should().Be(EstadoAptitudInbound.NoApto);
        anterior.EstadosObservados.Single().Causa.Should().Be(CausaNoAptitudInbound.SinDocumentoValidado);
        var posterior = await handler.Handle(consulta with { Fecha = hoy }, default);
        var veredicto = posterior!.VeredictosMaterializados.Should().ContainSingle().Which;
        veredicto.Id.Should().Be(propio.Id);
        veredicto.RegistradoPorUsuarioId.Should().Be(autor);
        veredicto.MaterializadoEnUtc.Should().Be(medianoche.AddSeconds(7));
        posterior.EstadosObservados.Single().Estado.Should().Be(EstadoAptitudInbound.NoApto);
        posterior.EstadosObservados.Single().ObservadoDesde.Should().Be(hoy);
        posterior.EstadosObservados.Single().Causa.Should().Be(CausaNoAptitudInbound.Vencido);
        posterior.EstadosObservados.Single().Vencimiento.Should().Be(ayer);
        (await handler.Handle(consulta with { Fecha = hoy.AddDays(1) }, default)).Should().BeNull();
        registro.Filas.Select(f => f.Filas).Should().Equal(1, 2);
    }

    private sealed class DatosExpediente : IEvidenciasInboundQueryContext, IVeredictosInboundQueryContext, ITenantActual
    {
        public Guid? TenantId { get; set; } = Guid.NewGuid();
        public List<EvidenciaInbound> Evidencias { get; } = [];
        public List<VeredictoInbound> Actos { get; } = [];
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(Evidencias.AsQueryable());
        public IQueryable<VeredictoInbound> VeredictosInbound => new TestAsyncQueryable<VeredictoInbound>(Actos.AsQueryable());
    }

    [Theory]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, false, true, true, true, true)]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, false, true, true, false, false)]
    [InlineData(CapacidadInbound.LeerInbound, true, false, false, true, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, false, false, false, true, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, true, true, false, true, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, true, true, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, false, false, true, true, false)]
    [InlineData(CapacidadInbound.ValidarInbound, true, false, false, true, false, true, false)]
    public async Task Lee_el_historial_del_contrato_visible_solo_desde_gestion_con_ambito_del_Tenant_entero(
        CapacidadInbound concedida, bool ladoGestion, bool fechaFutura, bool idVacio,
        bool centroVisible, bool enCartera, bool tenantEntero, bool devuelveEstado)
    {
        var reloj = new RelojFijo(DiaDeNegocio.Hoy());
        var hoy = DiaDeNegocio.Hoy(reloj);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), hoy.AddDays(-1), null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, hoy, hoy)!;
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var alcance = new AlcancePorAsignacionDeCartera(tenantEntero, ladoGestion,
            enCartera ? contrato.ClienteEmpresarialId : Guid.NewGuid(),
            centroVisible ? contrato.CentroId : Guid.NewGuid());
        var historial = new Historial(contrato, (estado, cambio));
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(
            historial, contratos, alcance, new Autorizacion(concedida), reloj);
        var visibilidad = new PuedeConsultarHistorialContratoQueryHandler(contratos, alcance, new Autorizacion(concedida));
        var ofreceHistorial = await visibilidad.Handle(new(contrato.Id), CancellationToken.None);
        ofreceHistorial.Should().Be(concedida == CapacidadInbound.ValidarInbound && ladoGestion
            && tenantEntero && centroVisible && enCartera);
        (await visibilidad.Handle(new(Guid.NewGuid()), CancellationToken.None)).Should().BeFalse();

        var resultado = await handler.Handle(new(contrato.Id, participacion.Id, idVacio ? Guid.Empty : null,
            estado.TipoDocumentoId, fechaFutura ? hoy.AddDays(1) : hoy), CancellationToken.None);

        historial.Esperas.Should().Be(devuelveEstado || fechaFutura ? 1 : 0);
        resultado.Should().Be(devuelveEstado ? new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy) : null);
    }

    [Fact]
    public async Task La_retirada_escribe_su_transicion_y_desde_ese_dia_la_consulta_no_devuelve_el_estado_anterior()
    {
        // Contrato sin fin y Participación activa: la fecha de la retirada solo puede salir de su propia transición.
        var hoy = DiaDeNegocio.Hoy();
        var inicio = hoy.AddDays(-3);
        var retiradaEl = hoy.AddDays(-1);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var alta = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, inicio)!;

        var retirada = estado.Aplicar(null, null, null, retiradaEl);

        retirada.Should().NotBeNull();
        retirada!.FechaEfecto.Should().Be(retiradaEl);
        retirada.Estado.Should().BeNull();
        var handler = Handler(contrato, estado, hoy, alta, retirada);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId, inicio);
        var apto = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null);
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(apto);
        (await handler.Handle(consulta with { Fecha = retiradaEl.AddDays(-1) }, CancellationToken.None)).Should().Be(apto);
        (await handler.Handle(consulta with { Fecha = retiradaEl }, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta with { Fecha = hoy }, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Un_requisito_que_reaparece_tras_su_retirada_vuelve_a_tener_estado_solo_desde_su_nueva_transicion()
    {
        var hoy = DiaDeNegocio.Hoy();
        var inicio = hoy.AddDays(-4);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var alta = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, inicio)!;
        var retirada = estado.Aplicar(null, null, null, inicio.AddDays(1))!;
        var vuelta = estado.Aplicar(nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.Vencido), null,
            inicio.AddDays(3))!;
        var handler = Handler(contrato, estado, hoy, alta, retirada, vuelta);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId,
            inicio.AddDays(2));

        (await handler.Handle(consulta, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta with { Fecha = inicio.AddDays(3) }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, null));
    }

    [Fact]
    public async Task La_retirada_de_la_Participacion_no_borra_los_dias_cerrados_antes_de_procesarla()
    {
        var hoy = DiaDeNegocio.Hoy();
        var ayer = hoy.AddDays(-1);
        var inicio = ayer.AddDays(-1);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);
        var participacion = contrato.AnadirParticipacion(Guid.NewGuid(), inicio);
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacion, Guid.NewGuid());
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var alta = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, inicio)!;
        contrato.RetirarParticipacionPorId(participacion.Id, ayer, Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(hoy));
        var retirada = estado.Aplicar(null, null, null, hoy)!;
        var handler = Handler(contrato, estado, hoy, alta, retirada);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId, inicio);

        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null));
        (await handler.Handle(consulta with { Fecha = ayer }, CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null));
        (await handler.Handle(consulta with { Fecha = hoy }, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Una_retirada_observada_tarde_no_alarga_el_estado_mas_alla_del_fin_pactado()
    {
        var hoy = DiaDeNegocio.Hoy();
        var fin = hoy.AddDays(-3);
        var inicio = fin.AddDays(-2);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, fin, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var alta = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, inicio)!;
        var retirada = estado.Aplicar(null, null, null, hoy.AddDays(-1))!;
        var handler = Handler(contrato, estado, hoy, alta, retirada);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId, fin);

        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null));
        (await handler.Handle(consulta with { Fecha = fin.AddDays(1) }, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task El_cierre_real_retroactivo_respeta_los_dias_cerrados_hasta_la_baja()
    {
        var hoy = DiaDeNegocio.Hoy();
        var inicio = hoy.AddDays(-5);
        var cierre = hoy.AddDays(-3);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var alta = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, inicio)!;
        contrato.Finalizar(cierre, hoy);
        var retirada = estado.Aplicar(null, null, null, hoy)!;
        var handler = Handler(contrato, estado, hoy, alta, retirada);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId, cierre);

        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null));
        (await handler.Handle(consulta with { Fecha = cierre.AddDays(1) }, CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null));
        (await handler.Handle(consulta with { Fecha = hoy }, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task El_historial_del_mismo_tipo_documental_se_aisla_por_participacion_de_empresa_en_el_contrato()
    {
        var hoy = DiaDeNegocio.Hoy();
        var ayer = hoy.AddDays(-1);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ayer, null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        var primera = contrato.Participaciones.Single();
        var segunda = contrato.AnadirParticipacion(Guid.NewGuid(), ayer);
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(segunda, Guid.NewGuid());
        var tipoDocumentoId = Guid.NewGuid();
        var apto = new EstadoCumplimientoInbound(contrato.Id, primera.Id, primera.EmpresaContratistaId, Guid.Empty, tipoDocumentoId);
        var noApto = new EstadoCumplimientoInbound(contrato.Id, segunda.Id, segunda.EmpresaContratistaId, Guid.Empty, tipoDocumentoId);
        var historial = new Historial(contrato,
            (apto, apto.Aplicar(nameof(EstadoAptitudInbound.Apto), null, hoy, ayer)!),
            (noApto, noApto.Aplicar(nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.Vencido), ayer, hoy)!));
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(historial, contratos,
            new AlcancePorAsignacionDeCartera(true, true, contrato.ClienteEmpresarialId, contrato.CentroId),
            new Autorizacion(CapacidadInbound.ValidarInbound), new RelojFijo(hoy));

        Task<CumplimientoInboundAFechaDto?> Consultar(Guid participacionId) =>
            handler.Handle(new(contrato.Id, participacionId, null, tipoDocumentoId, hoy), CancellationToken.None);

        (await Consultar(primera.Id)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));
        (await Consultar(segunda.Id)).Should().Be(
            new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, ayer));
        (await Consultar(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task El_estado_del_Trabajador_no_sustituye_al_de_Empresa_y_un_fallo_de_lectura_no_es_un_dia_sin_datos()
    {
        var hoy = DiaDeNegocio.Hoy();
        var ayer = hoy.AddDays(-1);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ayer.AddDays(-1), null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.NewGuid(), Guid.NewGuid());
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.EnTolerancia), null, ayer, ayer)!;
        var historial = new Historial(contrato, (estado, cambio));
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(historial, contratos,
            new AlcancePorAsignacionDeCartera(true, true, contrato.ClienteEmpresarialId, contrato.CentroId),
            new Autorizacion(CapacidadInbound.ValidarInbound), new RelojFijo(hoy));
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id,
            estado.TrabajadorOrigenId, estado.TipoDocumentoId, ayer);

        (await handler.Handle(consulta, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.EnTolerancia, null, ayer));
        (await handler.Handle(consulta with { TrabajadorOrigenId = null }, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta with { Fecha = ayer.AddDays(-1) }, CancellationToken.None)).Should().BeNull();

        historial.FallaLectura = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.Handle(consulta, CancellationToken.None));
    }

    [Fact]
    public async Task Sin_vigencia_observada_o_sin_vinculo_de_la_Participacion_no_se_expone_el_cambio()
    {
        var hoy = DiaDeNegocio.Hoy();
        var ayer = hoy.AddDays(-1);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ayer, null, null);
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, hoy, ayer)!;
        var historial = new Historial(contrato, (estado, cambio));
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(historial, contratos, new AlcanceDatosServiceFalso(),
            new Autorizacion(CapacidadInbound.ValidarInbound), new RelojFijo(hoy));
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId, ayer);
        (await handler.Handle(consulta, CancellationToken.None)).Should().BeNull();
        contrato.VincularTenantContratista(Guid.NewGuid());
        historial.Vigencias.Clear();
        (await handler.Handle(consulta, CancellationToken.None)).Should().BeNull();
        historial.Vigencias.Add(VigenciaCumplimientoInbound.Observar(contrato, hoy, null, null)!);
        (await handler.Handle(consulta, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta with { Fecha = hoy }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));
    }

    [Fact]
    public async Task Una_edicion_posterior_no_cambia_estado_causa_ni_vencimiento_y_la_salud_oculta_el_historial()
    {
        var hoy = DiaDeNegocio.Hoy();
        var ayer = hoy.AddDays(-1);
        var inicio = hoy.AddDays(-5);
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), inicio, null, null);
        contrato.VincularTenantContratista(Guid.NewGuid());
        var participacion = contrato.Participaciones.Single();
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.NoApto), nameof(CausaNoAptitudInbound.Vencido), inicio, ayer)!;
        var handler = Handler(contrato, estado, hoy, cambio);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacion.Id, null, estado.TipoDocumentoId, ayer);
        var esperado = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, inicio);
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(esperado);
        contrato.Actualizar(inicio, CambioNotasContrato.Conservar, Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(hoy));
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(esperado);
        estado.Aplicar(nameof(EstadoAptitudInbound.NoApto), null, null, hoy, revelaSalud: true).Should().BeNull();
        (await handler.Handle(consulta, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta with { Fecha = hoy }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, null, null));
    }

    private static ObtenerCumplimientoInboundAFechaQueryHandler Handler(
        ContratoAcceso contrato, EstadoCumplimientoInbound estado, DateOnly hoy, params CambioCumplimientoInbound[] cambios)
    {
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var historial = new Historial(contrato, cambios.Select(cambio => (estado, cambio)).ToArray());
        return new ObtenerCumplimientoInboundAFechaQueryHandler(historial, contratos,
            new AlcancePorAsignacionDeCartera(true, true, contrato.ClienteEmpresarialId, contrato.CentroId),
            new Autorizacion(CapacidadInbound.ValidarInbound), new RelojFijo(hoy));
    }

    private sealed class AlcancePorAsignacionDeCartera(bool tenantEntero, bool ladoGestion, Guid clienteEmpresarialId, Guid centroId)
        : AlcanceDatosServiceFalso(tieneAccesoTotal: false, ladoDeGestion: ladoGestion,
            clienteIdsVisibles: [clienteEmpresarialId], centroIdsVisibles: [centroId]), IAlcanceDatosService
    {
        public Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantEntero);
    }

    private sealed class Historial(ContratoAcceso contrato, params (EstadoCumplimientoInbound Estado, CambioCumplimientoInbound Cambio)[] entradas)
        : IEstadoCumplimientoInboundQueryContext
    {
        public Task<T> EnLecturaConfirmadaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken ct) => lectura(ct);
        public int Esperas { get; private set; }
        public bool FallaLectura { get; set; }
        public Task EsperarRecalculoAsync(Guid contratoId)
        {
            Esperas++;
            if (FallaLectura) throw new InvalidOperationException("No se pudo completar la lectura confirmada.");
            return Task.CompletedTask;
        }

        public List<VigenciaCumplimientoInbound> Vigencias { get; } =
            [VigenciaCumplimientoInbound.Observar(contrato, contrato.FechaInicio, null, null)!];
        public IQueryable<VigenciaCumplimientoInbound> VigenciasCumplimientoInbound =>
            new TestAsyncQueryable<VigenciaCumplimientoInbound>(Vigencias.AsQueryable());
        public IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound =>
            new TestAsyncQueryable<EstadoCumplimientoInbound>(entradas.Select(e => e.Estado).DistinctBy(e => e.Id).AsQueryable());
        public IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound =>
            new TestAsyncQueryable<CambioCumplimientoInbound>(entradas.Select(e => e.Cambio).AsQueryable());
    }

    private sealed class Autorizacion(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == concedida);
    }

    private sealed class RelojFijo(DateOnly hoy) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DiaDeNegocio.InicioEnUtc(hoy));
    }
}
