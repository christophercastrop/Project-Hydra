using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using MediatR;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class CentrosInboundQueriesTests
{
    private readonly Guid _tenantPropietario = Guid.NewGuid();
    private readonly Guid _tenantOperador = Guid.NewGuid();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly Empresa _titular;
    private readonly Centro _visible;
    private readonly Centro _otroCentroDelTenant;
    private readonly Centro _eliminado;
    private readonly Centro _ajeno;
    private readonly Empresa _otroCliente;
    private readonly Centro _centroDeOtroCliente;
    private readonly Centro _centroDeClienteDeBaja;
    private readonly Centro _centroConClienteDeOtroTenant;

    public CentrosInboundQueriesTests()
    {
        _titular = TenantDeEntidad.Fijar(
            Empresa.CrearComoCliente("Logística Delta Sur S.A.", "B10380202", false, null, null), _tenantPropietario);
        var otroTitular = TenantDeEntidad.Fijar(new Empresa("Montajes Moncayo S.L.", "B10380228"), _tenantOperador);
        _empresas.ListaEmpresas.AddRange([_titular, otroTitular]);

        _visible = TenantDeEntidad.Fijar(
            new Centro(_titular.Id, _titular.Id, "Planta Norte", direccion: "Polígono Malpica"), _tenantPropietario);
        _otroCentroDelTenant = TenantDeEntidad.Fijar(new Centro(_titular.Id, _titular.Id, "Planta Sur"), _tenantPropietario);
        _eliminado = TenantDeEntidad.Fijar(new Centro(_titular.Id, _titular.Id, "Planta de baja"), _tenantPropietario);
        _eliminado.MarcarComoEliminado(Guid.NewGuid());
        _ajeno = TenantDeEntidad.Fijar(new Centro(otroTitular.Id, otroTitular.Id, "Planta del Operador CAE"), _tenantOperador);
        _otroCliente = TenantDeEntidad.Fijar(
            Empresa.CrearComoCliente("Talleres Ebro S.L.", "B10380236", true, null, null), _tenantPropietario);
        var clienteDeBaja = TenantDeEntidad.Fijar(new Empresa("Conservas Jalón S.A.", "B10380244"), _tenantPropietario);
        clienteDeBaja.MarcarComoEliminado(Guid.NewGuid());
        _empresas.ListaEmpresas.AddRange([_otroCliente, clienteDeBaja]);

        // Mismo EmpresaId, distinto Cliente empresarial para la decisión del alta.
        _centroDeOtroCliente = TenantDeEntidad.Fijar(new Centro(_otroCliente.Id, _titular.Id, "Almacén Ebro"), _tenantPropietario);
        _centroDeClienteDeBaja = TenantDeEntidad.Fijar(
            new Centro(clienteDeBaja.Id, _titular.Id, "Planta de un Cliente empresarial de baja"), _tenantPropietario);
        // Centro del Tenant propietario cuyo Cliente empresarial apunta a una Empresa de otro Tenant: el emparejamiento
        // tiene que quedarse en el Tenant propietario también del lado de Empresas.
        _centroConClienteDeOtroTenant = TenantDeEntidad.Fijar(
            new Centro(otroTitular.Id, _titular.Id, "Planta con Empresa ajena"), _tenantPropietario);
        _centros.ListaCentros.AddRange([
            _otroCentroDelTenant, _eliminado, _ajeno, _visible, _centroDeOtroCliente, _centroDeClienteDeBaja,
            _centroConClienteDeOtroTenant]);
    }

    [Fact]
    public async Task El_Gestor_CAE_con_papel_Inbound_ve_los_Centros_activos_del_Tenant_propietario()
    {
        var alcance = new AlcanceConPapelInbound(idsVisibles: null);
        (await alcance.ObtenerCentroIdsVisiblesAsync()).Should().BeEmpty("fuera de la petición Inbound el papel no abre el ámbito");

        (await SelectorAsync(alcance)).Should().Equal(
            new CentroParaAltaContratoAccesoDto(_visible.Id, _visible.Nombre, _titular.Id, _titular.RazonSocial),
            new CentroParaAltaContratoAccesoDto(_otroCentroDelTenant.Id, _otroCentroDelTenant.Nombre, _titular.Id, _titular.RazonSocial),
            new CentroParaAltaContratoAccesoDto(
                _centroDeOtroCliente.Id, _centroDeOtroCliente.Nombre, _otroCliente.Id, _otroCliente.RazonSocial));
        (await FichaAsync(_visible.Id, alcance)).Should().Be(
            new CentroInboundDetalleDto(_visible.Id, _visible.Nombre, _visible.Direccion, _titular.RazonSocial));
        (await FichaAsync(_eliminado.Id, alcance)).Should().BeNull();
        (await FichaAsync(_ajeno.Id, alcance)).Should().BeNull();
    }

    [Fact]
    public async Task En_el_Tenant_de_origen_plantillas_y_porteria_conservan_los_Centros_el_orden_y_los_rotulos_del_Nucleo()
    {
        var usuario = new UsuarioInbound("Administrador", _tenantPropietario, PapelActivo.TenantDeOrigen);
        var empresa = TenantDeEntidad.Fijar(Empresa.CrearComoContraparte("Montajes Sur", "B10380194"), _tenantPropietario);
        _empresas.ListaEmpresas.Add(empresa);
        var almacen = TenantDeEntidad.Fijar(new Centro(empresa.Id, _titular.Id, "Almacén"), _tenantPropietario);
        _centros.ListaCentros.Add(almacen);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_visible.Id, almacen.Id]);
        var anteriores = await new ObtenerCentrosParaSelectorQueryHandler(_centros, _empresas, alcance)
            .Handle(new ObtenerCentrosParaSelectorQuery(), default);
        anteriores.Select(c => c.Id).Should().Equal([_visible.Id, almacen.Id]);
        var mediador = new MediatorFalso { Respuesta = anteriores };
        var handler = new ObtenerCentrosParaGestionInboundQueryHandler(
            new AutorizacionInbound(usuario), usuario, mediador, _centros, _empresas, alcance);

        var resultado = await EnviarAsync(new ObtenerCentrosParaGestionInboundQuery(), handler);

        mediador.Enviados.Should().ContainSingle().Which.Should().Be(new ObtenerCentrosParaSelectorQuery());
        resultado.Should().Equal(anteriores);
    }

    [Fact]
    public async Task La_gestion_conserva_el_nombre_del_Centro_aunque_el_alta_de_contratos_no_lo_ofrezca()
    {
        var usuario = new UsuarioInbound("GestorCae", _tenantOperador);
        var alcance = new AlcanceConPapelInbound([_visible.Id, _centroDeOtroCliente.Id], [_titular.Id]);
        var mediador = new MediatorFalso
        {
            Respuesta = new CentroParaPublicarInformacionDto[]
            {
                new(_visible.Id, _visible.Nombre),
                new(_centroDeOtroCliente.Id, _centroDeOtroCliente.Nombre)
            }
        };
        var handler = new ObtenerCentrosParaGestionInboundQueryHandler(
            new AutorizacionInbound(usuario), usuario, mediador, _centros, _empresas, alcance);

        (await SelectorAsync(alcance)).Should().ContainSingle().Which.Id.Should().Be(_visible.Id);
        var resultado = await EnviarAsync(new ObtenerCentrosParaGestionInboundQuery(), handler);

        mediador.Enviados.Should().ContainSingle().Which.Should().Be(new ObtenerCentrosParaPublicarInformacionQuery());
        resultado.Should().BeEquivalentTo(new[]
        {
            new CentroSelectorDto(_visible.Id, _visible.Nombre, _titular.RazonSocial, string.Empty, _titular.Id),
            new CentroSelectorDto(_centroDeOtroCliente.Id, _centroDeOtroCliente.Nombre, string.Empty, string.Empty)
        });
    }

    [Fact]
    public async Task Sin_recorte_de_cartera_Inbound_conserva_el_Centro_pero_no_ofrece_la_Empresa_sin_EsCritico()
    {
        var empresa = TenantDeEntidad.Fijar(Empresa.CrearComoContraparte("Montajes Sur", "B10380194"), _tenantPropietario);
        var centro = TenantDeEntidad.Fijar(new Centro(empresa.Id, _titular.Id, "Nave"), _tenantPropietario);
        _empresas.ListaEmpresas.Add(empresa);
        _centros.ListaCentros.Add(centro);
        var usuario = new UsuarioInbound("GestorCae", _tenantOperador);
        var mediador = new MediatorFalso
        {
            Respuesta = new CentroParaPublicarInformacionDto[]
            {
                new(centro.Id, centro.Nombre),
                new(_visible.Id, _visible.Nombre)
            }
        };
        var handler = new ObtenerCentrosParaGestionInboundQueryHandler(
            new AutorizacionInbound(usuario), usuario, mediador, _centros, _empresas, new AlcanceConPapelInbound(null));

        var resultado = await EnviarAsync(new ObtenerCentrosParaGestionInboundQuery(), handler);

        resultado.Should().BeEquivalentTo(new[]
        {
            new CentroSelectorDto(centro.Id, centro.Nombre, string.Empty, string.Empty),
            new CentroSelectorDto(_visible.Id, _visible.Nombre, _titular.RazonSocial, string.Empty, _titular.Id)
        });
    }

    [Fact]
    public async Task El_selector_ofrece_lo_que_acepta_el_alta_salvo_la_baja_de_la_Empresa_del_Centro()
    {
        var contratista = TenantDeEntidad.Fijar(Empresa.CrearComoContraparte("Montajes Sur", "B10380194"), _tenantPropietario);
        var empresaDeBaja = TenantDeEntidad.Fijar(new Empresa("Transportes Sur", "B10380251"), _tenantPropietario);
        empresaDeBaja.MarcarComoEliminado(Guid.NewGuid());
        _empresas.ListaEmpresas.AddRange([contratista, empresaDeBaja]);
        var excepcion = TenantDeEntidad.Fijar(new Centro(_titular.Id, empresaDeBaja.Id, "Nave"), _tenantPropietario);
        _centros.ListaCentros.Add(excepcion);

        // El comando confía en los filtros globales de Centros. El doble del selector, en cambio, conserva todas las filas.
        var centrosDelComando = new CentrosQueryContextFalso();
        centrosDelComando.ListaCentros.AddRange(_centros.ListaCentros.Where(c => c.TenantId == _tenantPropietario && !c.EstaEliminado));
        var alcance = new AlcanceConPapelInbound(idsVisibles: null, clienteIdsVisibles: [_titular.Id, _otroCliente.Id]);
        var usuario = new UsuarioInbound("GestorCae", _tenantOperador);
        var alta = new CrearContratoAccesoCommandHandler(
            new ContratoAccesoRepositorioFalso(), centrosDelComando, _empresas, new ContratosAccesoQueryContextFalso(),
            alcance, usuario, new TenantActualFijo(_tenantPropietario), new UnitOfWorkFalso(), new AutorizacionInbound(usuario),
            new TransaccionDeComandoFalsa(), new Requisitos.CatalogoBaseQueryContextFalso(),
            new RetirarConFechaCommandsTests.ActividadesFalsas(), TimeProvider.System,
            new SinRiesgosDeOrigen(), new ActorAuditoriaFijoFalso(), new Common.AlcanceMemoizadoFalso(alcance), requisitos: null!);
        var ofrecidos = (await SelectorAsync(alcance)).Select(c => c.Id).ToHashSet();
        ofrecidos.Should().BeEquivalentTo([_visible.Id, _otroCentroDelTenant.Id, _centroDeOtroCliente.Id]);

        foreach (var centro in _centros.ListaCentros)
        {
            var resultado = await EnviarAsync(new CrearContratoAccesoCommand(
                centro.ClienteId, centro.Id, contratista.Id, new DateOnly(2026, 1, 1), null, null,
                ContactoNombre: "Ana", ContactoCorreo: "ana@example.com"), alta);
            resultado.EsExitoso.Should().Be(ofrecidos.Contains(centro.Id) || centro.Id == excepcion.Id,
                "el único Centro admitido que no se ofrece es el de Empresa de baja. Centro probado: {0}", centro.Nombre);
        }
    }

    [Fact]
    public async Task Un_Centro_cuyo_Cliente_empresarial_esta_de_baja_o_es_de_otro_Tenant_no_se_lee()
    {
        var alcance = new AlcanceConPapelInbound(idsVisibles: null);

        (await SelectorAsync(alcance)).Select(c => c.Id).Should()
            .NotContain([_centroDeClienteDeBaja.Id, _centroConClienteDeOtroTenant.Id]);
        (await FichaAsync(_centroDeClienteDeBaja.Id, alcance)).Should().BeNull();
        (await FichaAsync(_centroConClienteDeOtroTenant.Id, alcance)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ambas_lecturas_exigen_que_la_otra_Empresa_del_Centro_siga_activa_en_el_Tenant_propietario(bool deBaja)
    {
        var alcance = new AlcanceConPapelInbound(idsVisibles: null);
        // El Cliente empresarial de este Centro sigue visible. Solo cambia la Empresa referenciada por EmpresaId.
        if (deBaja)
            _titular.MarcarComoEliminado(Guid.NewGuid());
        else
            TenantDeEntidad.Fijar(_titular, _tenantOperador);

        (await SelectorAsync(alcance)).Select(c => c.Id).Should().NotContain(_centroDeOtroCliente.Id);
        (await FichaAsync(_centroDeOtroCliente.Id, alcance)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_selector_y_la_ficha_excluyen_el_Centro_visible_cuyo_Cliente_empresarial_rechaza_el_alta(bool sinRecorteDeCentros)
    {
        var alcance = new AlcanceConPapelInbound(
            idsVisibles: sinRecorteDeCentros ? null : [_visible.Id, _otroCentroDelTenant.Id, _centroDeOtroCliente.Id],
            clienteIdsVisibles: [_titular.Id]);

        (await SelectorAsync(alcance)).Select(c => c.Id).Should().BeEquivalentTo([_visible.Id, _otroCentroDelTenant.Id]);
        (await FichaAsync(_visible.Id, alcance)).Should().NotBeNull();
        (await FichaAsync(_centroDeOtroCliente.Id, alcance)).Should().BeNull();
    }

    [Fact]
    public async Task Ambas_lecturas_respetan_el_ambito_efectivo_acotado_a_un_Centro()
    {
        var alcance = new AlcanceConPapelInbound([_visible.Id]);

        (await SelectorAsync(alcance)).Should().ContainSingle().Which.Id.Should().Be(_visible.Id);
        (await FichaAsync(_visible.Id, alcance)).Should().NotBeNull();
        (await FichaAsync(_otroCentroDelTenant.Id, alcance)).Should().BeNull();
    }

    [Fact]
    public async Task Cada_lectura_exige_su_capacidad_Inbound()
    {
        var alcance = new AlcanceConPapelInbound(idsVisibles: null);

        (await SelectorAsync(alcance, rol: "Consulta")).Should().BeEmpty();
        (await FichaAsync(_visible.Id, alcance, rol: "Consulta")).Should().NotBeNull();
        (await SelectorAsync(alcance, rol: "ControlAcceso")).Should().BeEmpty();
        (await FichaAsync(_visible.Id, alcance, rol: "ControlAcceso")).Should().BeNull();
    }

    [Fact]
    public async Task Sin_Tenant_propietario_resuelto_ambas_lecturas_fallan_cerrado()
    {
        var alcance = new AlcanceConPapelInbound(idsVisibles: null);

        (await SelectorAsync(alcance, sinTenant: true)).Should().BeEmpty();
        (await FichaAsync(_visible.Id, alcance, sinTenant: true)).Should().BeNull();
    }

    private Task<IReadOnlyList<CentroParaAltaContratoAccesoDto>> SelectorAsync(
        IAlcanceDatosService alcance, string rol = "GestorCae", bool sinTenant = false) =>
        EnviarAsync(new ObtenerCentrosParaAltaContratoAccesoQuery(), new ObtenerCentrosParaAltaContratoAccesoQueryHandler(
            _centros, _empresas, alcance, Autorizacion(rol), new TenantActualFijo(sinTenant ? null : _tenantPropietario)));

    private Task<CentroInboundDetalleDto?> FichaAsync(
        Guid centroId, IAlcanceDatosService alcance, string rol = "GestorCae", bool sinTenant = false) =>
        EnviarAsync(new ObtenerCentroInboundPorIdQuery(centroId), new ObtenerCentroInboundPorIdQueryHandler(
            _centros, _empresas, alcance, Autorizacion(rol), new TenantActualFijo(sinTenant ? null : _tenantPropietario)));

    private AutorizacionInbound Autorizacion(string rol) => new(new UsuarioInbound(rol, _tenantOperador));

    private static Task<TRespuesta> EnviarAsync<TPeticion, TRespuesta>(
        TPeticion peticion, IRequestHandler<TPeticion, TRespuesta> handler) where TPeticion : IRequest<TRespuesta> =>
        new AmbitoInboundBehavior<TPeticion, TRespuesta>().Handle(
            peticion, ct => handler.Handle(peticion, ct), CancellationToken.None);

    private sealed class UsuarioInbound(string rol, Guid tenantOrigenId, PapelActivo papel = PapelActivo.Inbound)
        : CurrentUserServiceFalso(Guid.NewGuid(), rol, tenantOrigenId), ICurrentUserService
    {
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class AlcanceConPapelInbound(IReadOnlyList<Guid>? idsVisibles, IReadOnlyList<Guid>? clienteIdsVisibles = null)
        : AlcanceDatosServiceFalso, IAlcanceDatosService
    {
        public new Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(AmbitoPeticionInbound.Activo ? idsVisibles : []);

        public new Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(AmbitoPeticionInbound.Activo ? clienteIdsVisibles : []);
    }
}
