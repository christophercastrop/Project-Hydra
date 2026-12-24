using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Búsqueda global de un Trabajador de una Empresa contratista: quién sale, qué dice la fila y qué no, y que su «Puede entrar hoy»
/// es el de «Aptos hoy». El Centro tiene un requisito que bloquea, el de la aptitud médica. Los datos son ficticios.
/// </summary>
public class BuscarTrabajadoresConAccesoTests
{
    // Miércoles 17/11/2026, 11:00 en Madrid (10:00 UTC).
    private static readonly DateTimeOffset Ahora = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _tenantContratista = Guid.NewGuid();
    private readonly Guid _cliente = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly Guid _pilar = Guid.NewGuid();
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly PlantillaRequisitosRepositorioFalso _plantillas = new();
    private readonly List<EvidenciaInbound> _evidencias = [];
    private readonly MediadorDeNombres _mediador;
    private readonly TipoDocumento _aptitud;
    private readonly ContratoAcceso _contrato;

    public BuscarTrabajadoresConAccesoTests()
    {
        _mediador = new MediadorDeNombres(_contratos);
        _aptitud = new TipoDocumento("Certificado de aptitud médica", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
        _aptitud.EstablecerGrupo(GrupoTipoDocumento.VigilanciaDeLaSalud);
        _aptitud.EstablecerSoloConclusionAptitud(true);
        _tipos.ListaTiposDocumento.Add(_aptitud);
        _contrato = Contrato(_centro);
    }

    [Fact]
    public async Task Encuentra_por_parte_del_nombre_y_la_fila_solo_lleva_nombre_Empresa_Centro_y_si_puede_entrar()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");

        var resultado = await Buscar("  sanjuán ");

        resultado.HayMas.Should().BeFalse();
        resultado.Trabajadores.Should().Equal(
            new TrabajadorConAccesoDto(_pilar, _centro, "Pilar Sanjuán Aznar", "Empresa contratista", "Centro", PuedeEntrarHoy: true));
    }

    [Fact]
    public async Task Quien_no_puede_entrar_por_un_requisito_de_salud_sale_sin_ninguna_pista_del_motivo()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar", conclusion: ConclusionAptitud.NoApto);

        var fila = (await Buscar("pilar")).Trabajadores.Should().ContainSingle().Subject;

        fila.PuedeEntrarHoy.Should().BeFalse();
        typeof(TrabajadorConAccesoDto).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            ["TrabajadorId", "CentroId", "Nombre", "EmpresaContratista", "Centro", "PuedeEntrarHoy"],
            "ni documento de identidad, ni requisito, ni causa, ni fecha");
        fila.ToString().Should().NotContain("12345678Z").And.NotContain("aptitud");
    }

    [Theory]
    [InlineData("12345678Z", true)]
    [InlineData("12.345.678-z", true)]
    [InlineData("12345678A", false)]
    [InlineData("5678Z", false)]
    [InlineData("678Z", false)]
    [InlineData("12345678", false)]
    [InlineData("87654321X", false)]
    [InlineData("B12345674", false)]
    [InlineData("p", false)]
    [InlineData("  ", false)]
    public async Task El_documento_solo_se_busca_completo_y_valido(string termino, bool encontrado)
    {
        Dar(_pilar, "Pilar Sanjuán Aznar", documento: "12345678-Z");

        (await Buscar(termino)).Trabajadores.Should().HaveCount(encontrado ? 1 : 0);
    }

    [Fact]
    public async Task Fuera_de_la_cartera_del_actor_no_hay_nada_que_enseñar()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");

        (await Buscar("pilar", Cartera([_centro], [_cliente]))).Trabajadores.Should().ContainSingle();
        await SinPistas("pilar", Cartera([], [_cliente]));
        await SinPistas("pilar", Cartera([Guid.NewGuid()], [_cliente]));
        await SinPistas("pilar", Cartera([_centro], []));
        await SinPistas("pilar", new AlcanceDatosServiceFalso(ladoDeGestion: false));
    }

    [Fact]
    public async Task Sin_permiso_de_leer_sin_Tenant_o_desde_otro_Tenant_no_hay_nada_y_no_se_lee_ninguna_asignacion()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");

        foreach (var respuesta in new[]
                 {
                     await Buscar("pilar", autorizacion: new SinCapacidad()),
                     await Buscar("pilar", tenant: new TenantFijo(null)),
                     await Buscar("pilar", tenant: new TenantFijo(Guid.Empty)),
                     await Buscar("pilar", tenant: new TenantFijo(Guid.NewGuid())),
                 })
            respuesta.Should().BeEquivalentTo(TrabajadoresConAccesoDto.Vacio);

        _contratos.TenantsTecConsultados.Should().BeEmpty();
        _mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Rechazada)]
    public async Task Sin_la_asignacion_individual_confirmada_no_sale(EstadoAsignacionTrabajadorContrato estado)
    {
        _contratos.SembrarAsignacion(_contrato, _tenantContratista, _pilar, estado);
        Dar(_pilar, "Pilar Sanjuán Aznar");

        await SinPistas("pilar");
    }

    [Fact]
    public async Task Con_la_asignacion_retirada_deja_de_salir()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        (await Buscar("pilar")).Trabajadores.Should().ContainSingle();

        _contratos.AsignacionesIndividuales.Clear();

        await SinPistas("pilar");
    }

    [Theory]
    [InlineData("suspendido")]
    [InlineData("finalizado")]
    [InlineData("centro de baja")]
    public async Task Con_el_contrato_no_vigente_o_el_Centro_de_baja_no_sale(string caso)
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        if (caso == "suspendido")
            _contrato.Suspender();
        else if (caso == "finalizado")
            _contrato.Finalizar(new DateOnly(2026, 6, 30));
        else
            _contratos.CentrosDeBaja.Add(_centro);

        await SinPistas("pilar");
    }

    [Fact]
    public async Task Hay_una_fila_por_Trabajador_y_Centro_y_solo_de_los_Centros_visibles()
    {
        var otro = Contrato(Guid.NewGuid());
        var ajeno = Contrato(Guid.NewGuid());
        foreach (var contrato in new[] { _contrato, Contrato(_centro), otro, ajeno })
            Dar(_pilar, "Pilar Sanjuán Aznar", contrato: contrato);

        var filas = (await Buscar("pilar", Cartera([_centro, otro.CentroId], [_cliente]))).Trabajadores;

        filas.Select(f => (f.TrabajadorId, f.CentroId)).Should().BeEquivalentTo([(_pilar, _centro), (_pilar, otro.CentroId)]);
    }

    [Theory]
    [InlineData(5, 5, false)]
    [InlineData(6, 5, true)]
    [InlineData(40, 5, true)]
    public async Task Enseña_cinco_como_mucho_y_dice_si_hay_mas(int trabajadores, int filas, bool hayMas)
    {
        for (var i = 0; i < trabajadores; i++)
            Dar(Guid.NewGuid(), $"Pilar Número {i:00}");

        var resultado = await Buscar("pilar");

        resultado.Trabajadores.Should().HaveCount(filas);
        resultado.Trabajadores.Select(t => t.Nombre).Should().BeInAscendingOrder();
        resultado.HayMas.Should().Be(hayMas);
    }

    [Fact]
    public async Task Los_que_ya_no_estan_asignados_no_tapan_a_los_que_si()
    {
        for (var i = 0; i < 30; i++)
            Dar(Guid.NewGuid(), $"Pilar Anterior {i:00}");
        _contratos.AsignacionesIndividuales.Clear();
        Dar(_pilar, "Pilar Sanjuán Aznar");

        var resultado = await Buscar("pilar");

        resultado.Trabajadores.Should().ContainSingle().Which.TrabajadorId.Should().Be(_pilar);
        resultado.HayMas.Should().BeFalse();
    }

    [Fact]
    public async Task Una_identidad_anterior_que_la_ficha_ya_no_enseña_no_da_fila()
    {
        Dar(_pilar, "Pilar Anterior", documento: "87654321X", validada: Ahora.AddDays(-20));
        Dar(_pilar, "Pilar Sanjuán Aznar");

        await SinPistas("anterior");
        await SinPistas("87654321X");
        (await Buscar("sanjuán")).Trabajadores.Should().ContainSingle();
    }

    [Fact]
    public async Task Una_Empresa_contratista_que_el_actor_no_puede_ver_queda_sin_nombre()
    {
        Dar(_pilar, "Pilar Sanjuán Aznar");
        _mediador.EmpresasVisibles = false;

        (await Buscar("pilar")).Trabajadores.Should().ContainSingle().Which.EmpresaContratista.Should().BeNull();
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto)]
    [InlineData(ConclusionAptitud.NoApto)]
    public async Task Dice_lo_mismo_que_Aptos_hoy_tambien_con_la_proyeccion_restringida(ConclusionAptitud conclusion)
    {
        Dar(_pilar, "Pilar Sanjuán Aznar", conclusion: conclusion);
        Dar(Guid.NewGuid(), "Otra Persona");
        var fila = (await Buscar("pilar", autorizacion: new SoloLectura())).Trabajadores.Single();

        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo());
        var enLaFicha = (await new ObtenerAptosHoyDelCentroQueryHandler(_contratos, new EvidenciasFalsas(_evidencias),
                new PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, new AlcanceDatosServiceFalso(), new SoloLectura())
            .Handle(new ObtenerAptosHoyDelCentroQuery(_centro), CancellationToken.None)).Single(a => a.TrabajadorId == _pilar);

        enLaFicha.ProyeccionCompleta.Should().BeFalse("control: sin validar, la ficha usa la proyección restringida");
        fila.Nombre.Should().Be(enLaFicha.Nombre);
        fila.PuedeEntrarHoy.Should().Be(enLaFicha.Estado != EstadoAptitudInbound.NoApto);
        fila.PuedeEntrarHoy.Should().Be(conclusion == ConclusionAptitud.Apto);
    }

    private async Task SinPistas(string termino, IAlcanceDatosService? alcance = null) =>
        (await Buscar(termino, alcance)).Should().BeEquivalentTo(TrabajadoresConAccesoDto.Vacio);

    private async Task<TrabajadoresConAccesoDto> Buscar(
        string termino, IAlcanceDatosService? alcance = null, IAutorizacionInbound? autorizacion = null, ITenantActual? tenant = null)
    {
        using var reloj = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo());
        return await new BuscarTrabajadoresConAccesoQueryHandler(_contratos, new EvidenciasFalsas(_evidencias),
                new PlantillasRequisitosQueryContextFalso(_plantillas), _tipos, alcance ?? new AlcanceDatosServiceFalso(),
                autorizacion ?? new AutorizacionInboundQuePermite(), tenant ?? new TenantFijo(_tenant), new InvalidadorAlcanceInerte(),
                _mediador)
            .Handle(new BuscarTrabajadoresConAccesoQuery(termino), CancellationToken.None);
    }

    private static AlcanceDatosServiceFalso Cartera(IReadOnlyList<Guid> centros, IReadOnlyList<Guid> clientes) =>
        new(tieneAccesoTotal: false, centroIdsVisibles: centros, clienteIdsVisibles: clientes);

    // Cada Centro nuevo recibe su plantilla con la aptitud médica como requisito que bloquea.
    private ContratoAcceso Contrato(Guid centro)
    {
        var contrato = TenantDeEntidad.Fijar(
            ContratoAcceso.Crear(_cliente, centro, Guid.NewGuid(), new DateOnly(2026, 1, 1), null, null), _tenant);
        contrato.VincularTenantContratista(_tenantContratista);
        _contratos.ListaContratos.Add(contrato);
        if (_plantillas.Plantillas.All(p => p.CentroId != centro))
        {
            var plantilla = PlantillaRequisitos.ParaCentro(centro);
            plantilla.AnadirRequisito(_aptitud, requisitoBase: null, new AtributosRequisito(OrigenRequisito.PropioTenant,
                ModoVigenciaRequisito.Fija, 12, null, true, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
                AmbitoDocumentoRequisito.GeneralTec));
            _plantillas.Plantillas.Add(plantilla);
        }

        return contrato;
    }

    private void Dar(Guid trabajador, string nombre, ConclusionAptitud conclusion = ConclusionAptitud.Apto, ContratoAcceso? contrato = null,
        string documento = "12345678Z", DateTimeOffset? validada = null)
    {
        contrato ??= _contrato;
        _evidencias.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, _tenantContratista, Guid.NewGuid(), Guid.NewGuid()), _aptitud.Id,
            new EvidenciaInbound.Sujeto(trabajador, nombre, documento), new DateOnly(2026, 9, 1), null, soloConclusionAptitud: true,
            conclusion, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), (validada ?? Ahora).UtcDateTime));
        if (_contratos.AsignacionesIndividuales.All(a => a.ContratoAccesoId != contrato.Id || a.TrabajadorId != trabajador))
            _contratos.SembrarAsignacion(contrato, _tenantContratista, trabajador);
    }

    /// <summary>Responde los nombres de cada contrato, como la lectura de la ficha: una Empresa no visible no aporta nombre.</summary>
    private sealed class MediadorDeNombres(ContratosAccesoQueryContextFalso contratos) : ISender
    {
        public List<object> Enviados { get; } = [];
        public bool EmpresasVisibles { get; set; } = true;

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            var consulta = (ObtenerDatosDeFilasContratoAccesoQuery)(object)request;
            consulta.IncluirNombresDeParticipaciones.Should().BeTrue();
            IReadOnlyList<DatosFilaContratoAccesoDto> datos = contratos.ListaContratos.Where(c => consulta.ContratoIds.Contains(c.Id))
                .Select(c => new DatosFilaContratoAccesoDto(c.Id, null, null, "Centro", null)
                {
                    NombresPorParticipacion = EmpresasVisibles
                        ? c.Participaciones.ToDictionary(p => p.Id, _ => "Empresa contratista")
                        : new Dictionary<Guid, string>()
                }).ToList();
            return Task.FromResult((TResponse)datos);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class EvidenciasFalsas(List<EvidenciaInbound> evidencias) : IEvidenciasInboundQueryContext
    {
        public IQueryable<EvidenciaInbound> EvidenciasInbound => new TestAsyncQueryable<EvidenciaInbound>(evidencias.AsQueryable());
    }

    private sealed class SinCapacidad : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class SoloLectura : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(capacidad == CapacidadInbound.LeerInbound);
    }

    private sealed class TenantFijo(Guid? tenant) : ITenantActual
    {
        public Guid? TenantId { get; set; } = tenant;
    }

    private sealed class RelojFijo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Ahora;
    }
}
