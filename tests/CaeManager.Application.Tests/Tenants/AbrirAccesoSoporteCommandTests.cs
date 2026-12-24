using CaeManager.Application.Tenants.Commands.AbrirAccesoSoporte;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Tenants;

/// <summary>
/// El acceso de Soporte TALVEG a los datos de un Tenant propietario se abre solo en lectura (decisión D-2,
/// 2026-08-29) y exige haber superado el TOTP en la sesión, igual que una Sesión Privilegiada.
/// </summary>
public class AbrirAccesoSoporteCommandTests
{
    private readonly Guid _usuarioId = Guid.NewGuid();
    private readonly Tenant _plataforma = new("TALVEG");
    private readonly DelegacionTenant _delegacion;
    private readonly DelegacionTenantRepositorioFalso _delegaciones = new();
    private readonly AsignacionOperadorDelegadoRepositorioFalso _asignaciones = new();
    private readonly TenantsQueryContextFalso _tenants = new();
    private readonly RegistroActividadFalso _registro = new();
    private readonly UnitOfWorkFalso _unidad = new();

    public AbrirAccesoSoporteCommandTests()
    {
        _plataforma.MarcarComoPlataforma();
        _tenants.ListaTenants.Add(_plataforma);
        _delegacion = DelegacionTenant.ParaSoporte(_plataforma.Id, Guid.NewGuid());
        _delegaciones.Delegaciones.Add(_delegacion);
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("DireccionCae")]
    [InlineData("Administrador")]
    [InlineData("")]
    public void El_validador_rechaza_cualquier_rol_que_no_sea_de_solo_lectura(string rol)
    {
        var resultado = new AbrirAccesoSoporteCommandValidator().Validate(Comando(rol));

        resultado.Errors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be("Ese rol no está disponible para un acceso de soporte.");
    }

    [Fact]
    public void El_validador_admite_solo_lectura_que_es_el_valor_por_defecto()
    {
        var validador = new AbrirAccesoSoporteCommandValidator();

        validador.Validate(Comando("Consulta")).IsValid.Should().BeTrue();
        var porDefecto = new AbrirAccesoSoporteCommand(_delegacion.Id, "Incidencia de prueba", 2);
        porDefecto.Rol.Should().Be("Consulta");
        validador.Validate(porDefecto).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Sin_TOTP_superado_en_la_sesion_no_se_abre_aunque_el_doble_factor_este_activo()
    {
        var resultado = await AbrirAsync(superoTotp: false);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Soporte.TotpNoVerificado");
        _delegacion.EstaVigente(DateTime.UtcNow).Should().BeFalse("la ventana no llega a abrirse");
        _asignaciones.Asignaciones.Should().BeEmpty();
        _registro.Registros.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_TOTP_superado_se_abre_en_solo_lectura_y_queda_registrado()
    {
        var resultado = await AbrirAsync(superoTotp: true);

        resultado.EsExitoso.Should().BeTrue();
        _delegacion.EstaVigente(DateTime.UtcNow).Should().BeTrue();
        var asignacion = _asignaciones.Asignaciones.Should().ContainSingle().Subject;
        asignacion.UsuarioId.Should().Be(_usuarioId);
        asignacion.Rol.Should().Be("Consulta");
        _registro.Registros.Should().ContainSingle();
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Una_asignacion_previa_con_otro_rol_se_sustituye_por_la_de_solo_lectura()
    {
        _asignaciones.Agregar(new AsignacionOperadorDelegado(_delegacion.Id, _usuarioId, "GestorCae"));

        var resultado = await AbrirAsync(superoTotp: true);

        resultado.EsExitoso.Should().BeTrue();
        _asignaciones.Asignaciones.Should().ContainSingle().Which.Rol.Should().Be("Consulta");
    }

    private AbrirAccesoSoporteCommand Comando(string rol) => new(_delegacion.Id, "Incidencia de prueba", 2, rol);

    private Task<CaeManager.Domain.Common.Result> AbrirAsync(bool superoTotp) =>
        new AbrirAccesoSoporteCommandHandler(
            _delegaciones, _asignaciones, _tenants, _registro,
            new CurrentUserServiceFalso(_usuarioId, "Administrador", _plataforma.Id, tieneDobleFactorActivo: true, superoTotp: superoTotp),
            _unidad, new TransaccionDeComandoFalsa())
        .Handle(Comando("Consulta"), CancellationToken.None);

    private sealed class RegistroActividadFalso : IRegistroActividadSoporteRepository
    {
        public List<RegistroActividadSoporte> Registros { get; } = [];

        public void Agregar(RegistroActividadSoporte registro) => Registros.Add(registro);

        public Task<IReadOnlyList<RegistroActividadSoporte>> ObtenerPorDelegacionAsync(
            Guid delegacionTenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RegistroActividadSoporte>>(Registros);
    }
}
