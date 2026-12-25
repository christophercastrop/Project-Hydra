using CaeManager.Application.Alertas;
using CaeManager.Application.Alertas.Queries.ObtenerAlertas;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Bandeja.Queries.ObtenerBandejaGestor;
using CaeManager.Application.Bandeja.Queries.ObtenerMiTrabajoAgregado;
using CaeManager.Application.Documentos;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Alertas;

/// <summary>
/// Alertas, y las bandejas que salen de ellas, avisan con la fecha que manda en el acceso: la propia del documento o la que adelanta
/// la periodicidad de un Centro de Trabajo visible (decisión del 2026-12-24), en una sola fila por documento.
/// </summary>
public class AlertasConVencimientoDelCentroTests
{
    // Cuatro años justos: sumar 48 meses devuelve siempre el mismo día, también un 29 de febrero.
    private const int Meses = 48;
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly VigenciaDocumento DentroDeUnAnio = VigenciaDocumento.VenceEl(Hoy.AddYears(1));

    private readonly ConfiguracionQueryContextFalso _configuracion = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly AsignacionesQueryContextFalso _asignaciones = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly Empresa _empresa = new("Montajes Ebro");
    private readonly Empresa _clienteEmpresarial = Empresa.CrearComoCliente("Cliente SA", "B12345674", false, null, null);
    private readonly TipoDocumento _deTrabajador = new("Formación PRL", 12, true, 0, AmbitoAplicacion.Trabajador);
    private readonly TipoDocumento _deEmpresa = new("Seguro", 12, true, 1, AmbitoAplicacion.Empresa);
    private readonly Trabajador _trabajador;
    private readonly Centro _centro;

    public AlertasConVencimientoDelCentroTests()
    {
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
        _empresas.ListaEmpresas.AddRange([_empresa, _clienteEmpresarial]);
        _tipos.ListaTiposDocumento.AddRange([_deTrabajador, _deEmpresa]);
        _trabajador = Trabajador.DeEmpresa(_empresa.Id, "Ana", "Alba", "60005301A");
        _trabajadores.ListaTrabajadores.Add(_trabajador);
        _centro = new Centro(_clienteEmpresarial.Id, _empresa.Id, "Planta Norte");
        _centros.ListaCentros.Add(_centro);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(_trabajador.Id, _centro.Id, Hoy.AddMonths(-6)));
    }

    [Theory]
    [InlineData(-1, EstadoDocumento.Vencido)]
    [InlineData(3, EstadoDocumento.Urgente)]
    [InlineData(30, EstadoDocumento.Proximo)]
    public async Task Un_documento_vigente_por_su_fecha_avisa_con_la_del_Centro_y_dice_cual(int dias, EstadoDocumento estado)
    {
        var deTrabajador = DelTrabajador(Hoy.AddDays(dias), DentroDeUnAnio);
        var deEmpresa = DeLaEmpresa(Hoy.AddDays(dias), DentroDeUnAnio);
        Exigir(_deTrabajador, _centro);
        Exigir(_deEmpresa, _centro);

        var alertas = await ConsultarAsync();

        alertas.Select(a => a.DocumentoId).Should().BeEquivalentTo(new Guid?[] { deTrabajador.Id, deEmpresa.Id });
        foreach (var alerta in alertas)
        {
            alerta.FechaVencimiento.Should().Be(Hoy.AddDays(dias));
            alerta.Estado.Should().Be(estado);
            alerta.Adelanto!.FechaDelDocumento.Should().Be(Hoy.AddYears(1));
            alerta.Adelanto.Centros.Should().Equal(new CentroConPlazo(_centro.Id, "Planta Norte", Hoy.AddDays(dias), _clienteEmpresarial.Id));
        }
    }

    [Fact]
    public async Task Fuera_del_aviso_tambien_por_el_Centro_no_hay_alerta()
    {
        DelTrabajador(Hoy.AddDays(31), DentroDeUnAnio);
        DeLaEmpresa(Hoy.AddDays(31), DentroDeUnAnio);
        Exigir(_deTrabajador, _centro);
        Exigir(_deEmpresa, _centro);

        (await ConsultarAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task El_que_ya_avisaba_sale_una_sola_vez_y_con_la_fecha_mas_temprana()
    {
        DelTrabajador(Hoy.AddDays(-2), VigenciaDocumento.VenceEl(Hoy.AddDays(20)));
        Exigir(_deTrabajador, _centro);

        var alerta = (await ConsultarAsync()).Should().ContainSingle().Which;

        alerta.FechaVencimiento.Should().Be(Hoy.AddDays(-2));
        alerta.Estado.Should().Be(EstadoDocumento.Vencido);
        alerta.Adelanto!.FechaDelDocumento.Should().Be(Hoy.AddDays(20));
    }

    [Fact]
    public async Task Un_documento_sin_confirmar_avisa_si_un_Centro_le_pone_plazo()
    {
        DelTrabajador(Hoy.AddDays(5), VigenciaDocumento.SinConfirmar);
        Exigir(_deTrabajador, _centro);

        var alerta = (await ConsultarAsync()).Should().ContainSingle().Which;

        alerta.FechaVencimiento.Should().Be(Hoy.AddDays(5));
        alerta.Adelanto!.FechaDelDocumento.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_Centro_que_no_se_ve_ni_adelanta_ni_se_nombra(bool otroVisible)
    {
        DelTrabajador(Hoy.AddDays(-2), VigenciaDocumento.VenceEl(Hoy.AddDays(20)));
        DeLaEmpresa(Hoy.AddDays(-2), DentroDeUnAnio);
        Exigir(_deTrabajador, _centro);
        Exigir(_deEmpresa, _centro);
        var otro = new Centro(_clienteEmpresarial.Id, Guid.NewGuid(), "Planta Sur");
        _centros.ListaCentros.Add(otro);

        // Sin otro Centro la lista es vacía, que es ninguno: no «sin restricción».
        var alerta = (await ConsultarAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            trabajadorIdsVisibles: [_trabajador.Id], empresaIdsVisibles: [_empresa.Id],
            centroIdsVisibles: otroVisible ? [otro.Id] : []))).Should().ContainSingle("la del Trabajador, por su fecha propia").Which;

        alerta.FechaVencimiento.Should().Be(Hoy.AddDays(20));
        alerta.Estado.Should().Be(EstadoDocumento.Proximo);
        alerta.Adelanto.Should().BeNull();
    }

    [Fact]
    public async Task Sin_periodicidad_en_el_Centro_todo_sigue_como_estaba()
    {
        DelTrabajador(Hoy.AddDays(-2), VigenciaDocumento.VenceEl(Hoy.AddDays(20)));
        DeLaEmpresa(Hoy.AddDays(-2), DentroDeUnAnio);
        Exigir(_deTrabajador, _centro, meses: null);
        Exigir(_deEmpresa, _centro, meses: null);

        var alerta = (await ConsultarAsync()).Should().ContainSingle().Which;

        alerta.FechaVencimiento.Should().Be(Hoy.AddDays(20));
        alerta.Adelanto.Should().BeNull();
    }

    [Fact]
    public async Task El_filtro_por_Cliente_empresarial_conserva_el_adelanto_del_Trabajador_y_sigue_sin_los_de_Empresa()
    {
        var documento = DelTrabajador(Hoy.AddDays(3), DentroDeUnAnio);
        DeLaEmpresa(Hoy.AddDays(3), DentroDeUnAnio);
        Exigir(_deTrabajador, _centro);
        Exigir(_deEmpresa, _centro);

        var alertas = await Handler().Handle(new ObtenerAlertasQuery([_clienteEmpresarial.Id]), CancellationToken.None);

        var alerta = alertas.Should().ContainSingle().Which;
        alerta.DocumentoId.Should().Be(documento.Id);
        alerta.ClienteId.Should().Be(_clienteEmpresarial.Id);
        alerta.Adelanto.Should().NotBeNull();
    }

    [Fact]
    public async Task El_plazo_de_un_Centro_se_atribuye_a_su_Cliente_empresarial_y_no_al_principal_del_Trabajador()
    {
        var principal = OtroClienteConAsignacionReciente();
        DelTrabajador(Hoy.AddDays(-1), DentroDeUnAnio);
        Exigir(_deTrabajador, _centro);

        var alerta = (await ConsultarAsync()).Should().ContainSingle().Which;

        alerta.ClienteId.Should().Be(_clienteEmpresarial.Id);
        alerta.ClienteNombre.Should().Be("Cliente SA");
        alerta.CentroId.Should().Be(_centro.Id);
        (await PorClienteAsync(null)).Should().ContainSingle().Which.ClienteId.Should().Be(_clienteEmpresarial.Id);
        (await PorClienteAsync(_clienteEmpresarial.Id)).Should().ContainSingle().Which.Estado.Should().Be(EstadoDocumento.Vencido);
        (await PorClienteAsync(principal.Id)).Should().BeEmpty("en sus Centros el documento vale un año más");
    }

    [Fact]
    public async Task Agrupado_por_Cliente_empresarial_cada_uno_ve_la_fecha_de_sus_Centros()
    {
        var principal = OtroClienteConAsignacionReciente();
        DelTrabajador(Hoy.AddDays(-1), VigenciaDocumento.VenceEl(Hoy.AddDays(20)));
        Exigir(_deTrabajador, _centro);

        // Una sola fila donde no se agrupa, con la fecha que manda.
        (await ConsultarAsync()).Should().ContainSingle().Which.ClienteId.Should().Be(_clienteEmpresarial.Id);

        var todas = await PorClienteAsync(null);
        todas.Select(a => (a.ClienteId, a.Estado, a.FechaVencimiento, ConAdelanto: a.Adelanto is not null)).Should().BeEquivalentTo(new[]
        {
            ((Guid?)_clienteEmpresarial.Id, EstadoDocumento.Vencido, (DateOnly?)Hoy.AddDays(-1), true),
            ((Guid?)principal.Id, EstadoDocumento.Proximo, (DateOnly?)Hoy.AddDays(20), false)
        });
        // Pedidas de una en una (la página del listado) dicen lo mismo que todas juntas (sus recuentos).
        (await PorClienteAsync(_clienteEmpresarial.Id)).Should().BeEquivalentTo(todas.Where(a => a.ClienteId == _clienteEmpresarial.Id));
        (await PorClienteAsync(principal.Id)).Should().BeEquivalentTo(todas.Where(a => a.ClienteId == principal.Id));
    }

    [Fact]
    public async Task Agrupado_por_Cliente_empresarial_el_principal_que_adelanta_sale_una_sola_vez()
    {
        DelTrabajador(Hoy.AddDays(-1), VigenciaDocumento.VenceEl(Hoy.AddDays(20)));
        Exigir(_deTrabajador, _centro);

        var alerta = (await PorClienteAsync(null)).Should().ContainSingle("la fecha propia no suma otra del mismo documento").Which;

        alerta.FechaVencimiento.Should().Be(Hoy.AddDays(-1));
    }

    [Fact]
    public async Task Agrupado_por_Cliente_empresarial_dos_que_adelantan_no_se_nombran_los_Centros_entre_si()
    {
        var principal = OtroClienteConAsignacionReciente();
        var suCentro = _centros.ListaCentros.Single(c => c.ClienteId == principal.Id);
        DelTrabajador(Hoy.AddDays(-1), DentroDeUnAnio);
        Exigir(_deTrabajador, _centro);
        Exigir(_deTrabajador, suCentro);

        var alertas = await PorClienteAsync(null);

        alertas.Should().HaveCount(2);
        alertas.Single(a => a.ClienteId == _clienteEmpresarial.Id).Adelanto!.Centros.Select(c => c.CentroId).Should().Equal(_centro.Id);
        alertas.Single(a => a.ClienteId == principal.Id).Adelanto!.Centros.Select(c => c.CentroId).Should().Equal(suCentro.Id);
        // Las dos fechas empatan: sin agrupar, se prefiere el Cliente empresarial principal.
        (await ConsultarAsync()).Should().ContainSingle().Which.ClienteId.Should().Be(principal.Id);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(20)]
    public async Task Las_bandejas_llevan_la_fecha_y_el_Centro_de_la_alerta(int dias)
    {
        DelTrabajador(Hoy.AddDays(dias), DentroDeUnAnio);
        Exigir(_deTrabajador, _centro);
        var alertas = await ConsultarAsync();

        var cola = ObtenerBandejaGestorQueryHandler.Fusionar(alertas, [], [], [], [], [], [], Hoy, 48, 24);
        var proximos = ObtenerMiTrabajoAgregadoQueryHandler.MapearProximos(alertas);

        var item = cola.Concat(proximos).Should().ContainSingle().Which;
        item.Adelanto.Should().BeSameAs(alertas.Single().Adelanto);
    }

    // Otro Cliente empresarial cuyo Centro tiene la Asignación más reciente del Trabajador: es su Cliente principal.
    private Empresa OtroClienteConAsignacionReciente()
    {
        var otro = Empresa.CrearComoCliente("Otro Cliente SA", "B12345674", false, null, null);
        _empresas.ListaEmpresas.Add(otro);
        var centro = new Centro(otro.Id, _empresa.Id, "Planta Sur");
        _centros.ListaCentros.Add(centro);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(_trabajador.Id, centro.Id, Hoy.AddMonths(-1)));
        return otro;
    }

    // Como lo pide el listado de Clientes empresariales; null, los de todo el alcance.
    private Task<IReadOnlyList<AlertaDto>> PorClienteAsync(Guid? clienteId) => Handler().Handle(
        new ObtenerAlertasQuery(clienteId is { } id ? [id] : null, UnaPorClienteEmpresarial: true), CancellationToken.None);

    private Documento DelTrabajador(DateOnly venceEnElCentro, VigenciaDocumento vigencia) =>
        Agregar(Documento.DeTrabajador(_trabajador.Id, _deTrabajador.Id, venceEnElCentro.AddMonths(-Meses), vigencia));

    private Documento DeLaEmpresa(DateOnly venceEnElCentro, VigenciaDocumento vigencia) =>
        Agregar(Documento.DeEmpresa(_empresa.Id, _deEmpresa.Id, venceEnElCentro.AddMonths(-Meses), vigencia));

    private Documento Agregar(Documento documento)
    {
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    private void Exigir(TipoDocumento tipo, Centro centro, int? meses = Meses) => _tipos.ListaTiposDocumentoCentros.Add(
        new TipoDocumentoCentro(tipo.Id, centro.Id, periodicidadEspecialMeses: meses));

    private Task<IReadOnlyList<AlertaDto>> ConsultarAsync(AlcanceDatosServiceFalso? alcance = null) =>
        Handler(alcance).Handle(new ObtenerAlertasQuery(), CancellationToken.None);

    private ObtenerAlertasQueryHandler Handler(AlcanceDatosServiceFalso? alcance = null)
    {
        var proyectos = new ProyectosQueryContextFalso();
        return new(_configuracion, _documentos, _tipos, _trabajadores, _asignaciones, _centros, _empresas,
            new ResolverClientePrincipalService(_asignaciones, _centros, _empresas), alcance ?? new AlcanceDatosServiceFalso(),
            new DocumentosFaltantesService(_tipos, _documentos, _centros), proyectos, proyectos);
    }
}
