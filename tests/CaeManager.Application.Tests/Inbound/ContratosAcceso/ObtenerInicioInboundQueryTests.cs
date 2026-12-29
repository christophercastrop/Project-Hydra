using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class ObtenerInicioInboundQueryTests
{
    private readonly ContratosAccesoQueryContextFalso _contexto = new();
    private readonly Consultas _consultas = new();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Tenant _tenant = new();

    private sealed class Tenant : ITenantActual
    {
        public Guid? TenantId { get; set; } = Guid.NewGuid();
    }

    private sealed class Permisos(bool gestion) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.LeerInbound || gestion);
    }

    private Task<InicioInboundDto?> Leer(ParteInicioInbound parte, bool gestion = true, string? validacion = "true", AlcanceDatosServiceFalso? cartera = null) =>
        new ObtenerInicioInboundQueryHandler(new Permisos(gestion), cartera ?? new AlcanceDatosServiceFalso(),
            _contexto, _consultas, _tenant, new CurrentUserServiceFalso(Guid.NewGuid()), new InvalidadorAlcanceInerte(),
            new DisponibilidadColaInicioInbound(() => validacion)).Handle(new(parte), default);

    [Fact]
    public async Task Reutiliza_la_cola_y_las_reclamaciones_y_cuenta_una_vez_cada_Empresa()
    {
        var resumen = await Leer(ParteInicioInbound.Reclamaciones);

        resumen!.DocumentosPorValidar.Should().BeNull("contarlos es otra lectura, que las demás cifras no esperan");
        resumen.Reclamaciones.Should().Be(new ReclamacionesInicioInboundDto(2, 2, 3, 1));
        _consultas.Enviadas.OfType<ObtenerColaValidacionInboundQuery>().Should().BeEmpty();

        var recuento = await Leer(ParteInicioInbound.DocumentosPorValidar);

        recuento!.DocumentosPorValidar.Should().Be(0);
        recuento.Reclamaciones.Should().BeNull();
        _consultas.Enviadas.Should().NotContain(q => q is ContarAutorizacionesHoyQuery || q is ContarAsignacionesPendientesQuery,
            "el Inicio no enseña esos contadores y cada uno se paga en cada visita");
        _consultas.Enviadas.OfType<ObtenerReclamacionRequisitosInboundQuery>().Single().Modo.Should().Be(ModoAvisosVencimientoInbound.Proximos30Dias);
        _consultas.Enviadas.OfType<ObtenerColaValidacionInboundQuery>().Single().SinAntecedentesNiLotes.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Dice_si_hay_contratos_dentro_de_la_cartera_de_quien_mira(bool clienteEnCartera, bool esperado)
    {
        var cliente = Guid.NewGuid();
        _contexto.ListaContratos.Add(ContratoAcceso.Crear(cliente, _centro, Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(-10), null, null));
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centro],
            clienteIdsVisibles: [clienteEnCartera ? cliente : Guid.NewGuid()]);

        var resumen = await Leer(ParteInicioInbound.Reclamaciones, cartera: cartera);

        resumen!.HayContratosAlAlcance.Should().Be(esperado);
    }

    [Fact]
    public async Task Si_la_cola_cambia_mientras_se_cuenta_responde_sin_la_cifra()
    {
        _consultas.AlAbrir = () => throw new ColaValidacionCambianteException();

        var resumen = await Leer(ParteInicioInbound.DocumentosPorValidar);

        resumen.Should().NotBeNull("no es un fallo de la lectura");
        resumen!.DocumentosPorValidar.Should().BeNull("no es una cola vacía");
    }

    [Theory]
    [InlineData(ParteInicioInbound.Reclamaciones, true)]
    [InlineData(ParteInicioInbound.Reclamaciones, false)]
    [InlineData(ParteInicioInbound.DocumentosPorValidar, true)]
    [InlineData(ParteInicioInbound.DocumentosPorValidar, false)]
    public async Task Descarta_los_contadores_si_se_retira_la_cartera_durante_la_lectura(ParteInicioInbound parte, bool retirarCentro)
    {
        var centros = new List<Guid> { _centro };
        var empresas = new List<Guid> { Guid.NewGuid() };
        _consultas.AlContar = _consultas.AlAbrir = () => (retirarCentro ? centros : empresas).Clear();
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: centros, clienteIdsVisibles: empresas);
        (await Leer(parte, cartera: cartera)).Should().BeNull();
    }

    [Theory]
    [InlineData(ParteInicioInbound.Reclamaciones)]
    [InlineData(ParteInicioInbound.DocumentosPorValidar)]
    public async Task Solo_lectura_omite_las_consultas_restringidas(ParteInicioInbound parte)
    {
        var resumen = await Leer(parte, false, cartera: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centro]));
        resumen.Should().Be(new InicioInboundDto(DiaDeNegocio.Hoy(), null, null));
        _consultas.Enviadas.Should().OnlyContain(q => q is LineaInboundVigenteQuery);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("1")]
    public async Task Cola_desactivada_no_lista_documentos_del_Tenant_TEC(string? valor)
    {
        var resumen = await Leer(ParteInicioInbound.DocumentosPorValidar, validacion: valor);
        resumen!.DocumentosPorValidar.Should().BeNull();
        _consultas.Enviadas.OfType<ObtenerColaValidacionInboundQuery>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(ParteInicioInbound.Reclamaciones)]
    [InlineData(ParteInicioInbound.DocumentosPorValidar)]
    public async Task No_lee_con_transaccion_externa_ni_sin_linea_y_descarta_un_cambio_de_Tenant(ParteInicioInbound parte)
    {
        _contexto.HayTransaccionAbierta = true;
        (await Leer(parte)).Should().BeNull();
        _consultas.Enviadas.Should().BeEmpty();
        _contexto.HayTransaccionAbierta = false;
        _consultas.Vigente = false;
        (await Leer(parte)).Should().BeNull();
        _consultas.Enviadas.Should().ContainSingle().Which.Should().BeOfType<LineaInboundVigenteQuery>();
        _consultas.Vigente = true;
        _consultas.AlContar = _consultas.AlAbrir = () => _tenant.TenantId = Guid.NewGuid();
        (await Leer(parte)).Should().BeNull();
    }

    private Task<ColaTrabajoInboundDto?> Trabajo(bool habilitada = true, bool gestionar = true,
        SimulacionPlazosValidacionInbound? plazos = null, AlcanceDatosServiceFalso? alcance = null)
    {
        if (_contexto.ListaContratos.Count == 0)
            _contexto.ListaContratos.Add(ContratoAcceso.Crear(Guid.NewGuid(), _centro, Guid.NewGuid(),
                DiaDeNegocio.Hoy().AddDays(-10), null, null));
        var usuario = Guid.NewGuid();
        return new ObtenerColaTrabajoInboundQueryHandler(new Permisos(gestionar), alcance ?? new AlcanceDatosServiceFalso(),
            _contexto, _consultas, _tenant, new CurrentUserServiceFalso(usuario), new InvalidadorAlcanceInerte(),
            new DisponibilidadColaInicioInbound(() => habilitada.ToString()),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuario)), TimeProvider.System).Handle(new(_centro, 7, plazos), default);
    }

    [Fact]
    public async Task Espera_una_sola_lectura_interactiva_del_Centro_y_separa_la_perdida_del_plazo_simulado()
    {
        var hoy = DiaDeNegocio.Hoy();
        var manana = hoy.AddDays(1);
        var medianoche = DiaDeNegocio.InicioEnUtc(manana);
        var empresa = Guid.NewGuid();
        _consultas.Prioridades =
        [
            new(empresa, manana, AccionPrevisionInbound.RevisarVinculo, 6, 1),
            new(Guid.NewGuid(), manana, AccionPrevisionInbound.RevisarRequisitos, 4, 3)
        ];
        DocumentoPendienteInboundDto Fila(DateTime? limite, bool urgente = false, bool propio = false) =>
            new(Guid.NewGuid(), Guid.NewGuid(), "Seguro", null, null, null, null, null, null, "Delta", hoy, null,
                default, false, propio, medianoche.AddDays(-1))
            {
                PreviaPlazo = new(urgente, InicioPlazoValidacionInbound.Indexacion, null, limite, null, propio),
                NuevaVersionEnRevision = propio
            };

        var venceHoy = Fila(medianoche.AddTicks(-1), propio: true);
        var venceManana = Fila(medianoche);
        var sinFecha = Fila(null);
        var urgente = Fila(null, urgente: true);
        var urgenteManana = Fila(medianoche, urgente: true);
        _consultas.Documentos = [sinFecha, venceManana, urgente, venceHoy, urgenteManana];
        var regla = new SimulacionPlazosValidacionInbound(InicioPlazoValidacionInbound.Indexacion,
            TimeSpan.FromDays(2), TimeSpan.FromHours(4), []);
        var resultado = await Trabajo(plazos: regla);
        resultado!.PlazosSimulados.Should().BeTrue();
        resultado.HayAltasProgramadasSinValorar.Should().BeTrue();
        var tareas = resultado.Tareas;
        resultado.LecturaValidacion!.InicioUtc.Should().BeOnOrAfter(resultado.LecturaPrevision.FinUtc);
        tareas.Should().HaveCount(7);
        tareas[0].Validacion!.DocumentoOrigenId.Should().Be(urgenteManana.DocumentoOrigenId);
        tareas[1].Validacion!.DocumentoOrigenId.Should().Be(urgente.DocumentoOrigenId);
        tareas[2].Validacion.Should().Be(new ValidacionPendienteTrabajoDto(venceHoy.ContratoAccesoId,
            venceHoy.DocumentoOrigenId, true, true, venceHoy.PreviaPlazo));
        tareas[3].Prevision!.AfectadosEnElCentro.Should().Be(3);
        tareas[4].Prevision!.EmpresaContratistaId.Should().Be(empresa);
        tareas[5].Validacion!.DocumentoOrigenId.Should().Be(venceManana.DocumentoOrigenId);
        tareas[6].Validacion!.PlazoSimulado!.LimiteUtc.Should().BeNull();
        var apertura = _consultas.Enviadas.OfType<ObtenerColaValidacionInboundQuery>().Should().ContainSingle().Which;
        apertura.SoloCentroId.Should().Be(_centro);
        apertura.SinAntecedentesNiLotes.Should().BeTrue();
        apertura.SimularPlazos.Should().BeSameAs(regla);
    }

    [Fact]
    public async Task Sin_validacion_disponible_solo_devuelve_la_prevision_y_no_abre_originales()
    {
        _consultas.Prioridades = [new(Guid.NewGuid(), DiaDeNegocio.Hoy().AddDays(1), AccionPrevisionInbound.RevisarVinculo, 2, 1)];
        var cola = await Trabajo(habilitada: false);
        cola!.ValidacionDisponible.Should().BeFalse();
        cola.LecturaValidacion.Should().BeNull();
        cola.PlazosSimulados.Should().BeFalse();
        cola.Tareas.Should().ContainSingle().Which.Prevision.Should().Be(_consultas.Prioridades.Single());
        _consultas.Enviadas.OfType<ObtenerColaValidacionInboundQuery>().Should().BeEmpty();
    }

    [Fact]
    public async Task No_abre_originales_sin_permiso_y_descarta_un_cese_del_Centro_durante_la_lectura()
    {
        (await Trabajo(gestionar: false)).Should().BeNull();
        (await Trabajo(alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []))).Should().BeNull();
        _consultas.Enviadas.Should().BeEmpty();
        _consultas.AlAbrir = () => _contexto.CentrosDeBaja.Add(_centro);
        (await Trabajo()).Should().BeNull();
        _consultas.Enviadas.OfType<ObtenerColaValidacionInboundQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Descarta_la_cola_si_cambia_el_dia_o_la_cartera_del_Cliente_empresarial(bool cambiaDia)
    {
        var medianoche = DiaDeNegocio.InicioEnUtc(new DateOnly(2026, 10, 26));
        var reloj = new RelojCola { Ahora = medianoche.AddTicks(-1) };
        using var flujo = DiaDeNegocio.FijarRelojEnEsteFlujo(reloj);
        var empresas = new List<Guid> { Guid.NewGuid() };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centro],
            clienteIdsVisibles: empresas);
        _consultas.AlAbrir = () =>
        {
            if (cambiaDia)
                reloj.Ahora = medianoche;
            else
                empresas.Clear();
        };
        (await Trabajo(alcance: cartera)).Should().BeNull();
        _consultas.Enviadas.OfType<ObtenerColaValidacionInboundQuery>().Should().ContainSingle();
    }

    private sealed class RelojCola : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; }
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private sealed class Consultas : ISender
    {
        public List<object> Enviadas { get; } = [];
        public bool Vigente { get; set; } = true;
        public Action? AlContar { get; set; }
        public Action? AlAbrir { get; set; }
        public IReadOnlyList<PrioridadPrevisionInboundDto> Prioridades { get; set; } = [];
        public IReadOnlyList<DocumentoPendienteInboundDto> Documentos { get; set; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            if (request is ObtenerReclamacionRequisitosInboundQuery)
                AlContar?.Invoke();
            if (request is ObtenerColaValidacionInboundQuery)
                AlAbrir?.Invoke();
            object respuesta = request switch
            {
                LineaInboundVigenteQuery => Vigente,
                ObtenerColaValidacionInboundQuery => Documentos,
                ObtenerPrevisionAccesoInboundQuery q => new PrevisionAccesoInboundDto(q.CentroId, DiaDeNegocio.Hoy(),
                    DiaDeNegocio.Hoy().AddDays(q.Dias), true, 10, [], [])
                { Prioridades = Prioridades },
                ObtenerReclamacionRequisitosInboundQuery => Reclamaciones(),
                ContarAsignacionesPendientesQuery => 7,
                ContarAutorizacionesHoyQuery => 2,
                _ => throw new NotSupportedException()
            };
            return Task.FromResult((TResponse)respuesta);
        }

        private static ReclamacionRequisitosInboundDto Reclamaciones()
        {
            var pendiente = new RequisitoPendienteDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Seguro", default, null, null, false, null, null);
            var aviso = new AvisoVencimientoDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Seguro", default, null, null, null, null);
            var conPendientes = Guid.NewGuid();
            // Cuentan la que ya tenía pendientes (una sola vez) y la que solo tiene Trabajadores sin documentos; no la que espera veredicto.
            return new([new(conPendientes, null, [pendiente, pendiente], [aviso]), new(Guid.NewGuid(), null, [], [aviso])], 1)
            {
                Comprobaciones =
                [
                    new(Guid.NewGuid(), Guid.NewGuid(), conPendientes, 1, 1, 0),
                    new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, 2, 0),
                    new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, 0, 1),
                ],
            };
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
