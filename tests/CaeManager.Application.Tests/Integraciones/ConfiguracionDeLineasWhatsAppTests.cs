using CaeManager.Application.Common;
using CaeManager.Application.Integraciones.Commands.ActualizarLineaWhatsApp;
using CaeManager.Application.Integraciones.Commands.CrearLineaWhatsApp;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using EmpresaRepositorioFalso = CaeManager.Application.Tests.Documentos.EmpresaRepositorioFalso;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>Alta y edición de una línea de WhatsApp: quién la configura, para qué Cliente empresarial y con qué usuarios.</summary>
public class ConfiguracionDeLineasWhatsAppTests
{
    private const string TokenDeAntes = "token-de-antes";

    private readonly ConexionIntegracionRepositorioFalso _conexiones = new();
    private readonly LineaWhatsAppRepositorioFalso _lineas = new();
    private readonly IntegracionesQueryContextFalso _consultas = new();
    private readonly EmpresaRepositorioFalso _empresas = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly Guid _delTenant = Guid.NewGuid();
    private readonly Guid _deOtroTenant = Guid.NewGuid();
    private readonly ConexionIntegracion _conexion;
    private readonly LineaWhatsApp _linea;

    /// <summary>Solo ve a los usuarios indicados, para distinguir al que pertenece al Tenant del que no.</summary>
    private sealed class DirectorioCon(params Guid[] delTenant) : DirectorioUsuariosServiceFalso, IDirectorioUsuariosService
    {
        Task<bool> IDirectorioUsuariosService.EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken) =>
            Task.FromResult(delTenant.Contains(usuarioId));
    }

    public ConfiguracionDeLineasWhatsAppTests()
    {
        _conexion = new ConexionIntegracion("+34600000001", "Línea", null, ProveedorIntegracion.WhatsApp);
        _linea = new LineaWhatsApp(_conexion.Id, "numero-1", "waba-1", "+34600000001", TokenDeAntes, ModoAsignacionLinea.GestorFijo, _delTenant);
        _conexiones.Agregar(_conexion);
        _lineas.Agregar(_linea);
        _consultas.LineasLista.Add(_linea);
    }

    private Task<Result<Guid>> Crear(
        string? rol = "Administrador", string numero = "numero-2", Guid? comercial = null, Guid[]? reparto = null, Guid? clienteId = null,
        IAlcanceDatosService? alcance = null) =>
        new CrearLineaWhatsAppCommandHandler(
            _conexiones, _lineas, _consultas, _empresas, alcance ?? new AlcanceDatosServiceFalso(), new DirectorioCon(_delTenant),
            new CurrentUserServiceFalso(Guid.NewGuid(), rol), _unitOfWork).Handle(
            new CrearLineaWhatsAppCommand("Nueva", "+34600000002", numero, "waba-2", "token-nuevo",
                reparto is null ? ModoAsignacionLinea.GestorFijo : ModoAsignacionLinea.PoolInbound,
                reparto is null ? comercial ?? _delTenant : null, reparto ?? [], clienteId, null), CancellationToken.None);

    private Task<Result> Actualizar(string? rol = "Administrador", Guid? linea = null, Guid? comercial = null, Guid[]? reparto = null) =>
        new ActualizarLineaWhatsAppCommandHandler(
            _lineas, _conexiones, new DirectorioCon(_delTenant), new CurrentUserServiceFalso(Guid.NewGuid(), rol), _unitOfWork).Handle(
            new ActualizarLineaWhatsAppCommand(linea ?? _linea.Id, _conexion.Version, "token-nuevo",
                reparto is null ? ModoAsignacionLinea.GestorFijo : ModoAsignacionLinea.PoolInbound,
                reparto is null ? comercial ?? _delTenant : null, reparto ?? [], "Mensaje"), CancellationToken.None);

    private void NadaHaCambiado()
    {
        _conexiones.Conexiones.Should().Equal(_conexion);
        _lineas.Lineas.Should().Equal(_linea);
        (_linea.TokenAcceso, _linea.Modo, _linea.ComercialAsignadoId).Should().Be((TokenDeAntes, ModoAsignacionLinea.GestorFijo, (Guid?)_delTenant));
        _linea.MensajeAutoTriage.Should().BeNull();
        _linea.MiembrosPool.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData(null)]
    public async Task Solo_un_Administrador_configura_una_linea_y_a_los_demas_no_se_les_dice_si_ya_existe(string? rol)
    {
        (await Crear(rol)).Error.Codigo.Should().Be("Autorizacion.SoloAdministrador");
        (await Crear(rol, numero: "numero-1")).Error.Codigo.Should().Be("Autorizacion.SoloAdministrador");
        (await Actualizar(rol)).Error.Codigo.Should().Be("Autorizacion.SoloAdministrador");
        (await Actualizar(rol, linea: Guid.NewGuid())).Error.Codigo.Should().Be("Autorizacion.SoloAdministrador");

        NadaHaCambiado();
    }

    [Fact]
    public async Task Un_Administrador_crea_y_edita_la_linea()
    {
        var creada = await Crear();
        creada.EsExitoso.Should().BeTrue();
        _lineas.Lineas.Should().Contain(l => l.Id == creada.Valor && l.TokenAcceso == "token-nuevo" && l.ComercialAsignadoId == _delTenant);

        (await Actualizar(reparto: [_delTenant])).EsExitoso.Should().BeTrue();
        _linea.TokenAcceso.Should().Be("token-nuevo");
        _linea.MiembrosPool.Select(m => m.UsuarioId).Should().Equal(_delTenant);
        _unitOfWork.VecesGuardado.Should().Be(2);
    }

    [Fact]
    public async Task El_responsable_de_la_linea_tiene_que_ser_del_Tenant()
    {
        (await Crear(comercial: _deOtroTenant)).Error.Codigo.Should().Be("Integraciones.WhatsApp.UsuarioNoVisible");
        (await Actualizar(comercial: _deOtroTenant)).Error.Codigo.Should().Be("Integraciones.WhatsApp.UsuarioNoVisible");

        NadaHaCambiado();
    }

    [Fact]
    public async Task Todos_los_miembros_del_reparto_tienen_que_ser_del_Tenant()
    {
        (await Crear(reparto: [_delTenant, _deOtroTenant])).Error.Codigo.Should().Be("Integraciones.WhatsApp.UsuarioNoVisible");
        (await Actualizar(reparto: [_delTenant, _deOtroTenant])).Error.Codigo.Should().Be("Integraciones.WhatsApp.UsuarioNoVisible");

        NadaHaCambiado();
    }

    [Fact]
    public async Task El_Cliente_empresarial_de_la_linea_tiene_que_existir_y_estar_en_el_alcance()
    {
        var cliente = Empresa.CrearComoCliente("Cliente ajeno", "B12345674", false, null, null);
        _empresas.Empresas.Add(cliente);
        var sinEl = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [Guid.NewGuid()]);

        var ajeno = await Crear(clienteId: cliente.Id, alcance: sinEl);

        ajeno.EsFallido.Should().BeTrue();
        ajeno.Error.Codigo.Should().Be("Cliente.NoEncontrado");
        ajeno.Error.Should().Be((await Crear(clienteId: Guid.NewGuid())).Error);
        NadaHaCambiado();

        (await Crear(clienteId: cliente.Id)).EsExitoso.Should().BeTrue();
        _conexiones.Conexiones.Last().ClienteId.Should().Be(cliente.Id);
    }
}
