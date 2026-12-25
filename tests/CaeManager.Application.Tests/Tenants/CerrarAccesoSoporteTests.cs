using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Commands.CerrarAccesoSoporte;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using FluentAssertions;

namespace CaeManager.Application.Tests.Tenants;

/// <summary>Cerrar un acceso de soporte: solo desde el Tenant de plataforma que lo tiene, y deja su registro en el Tenant objetivo.</summary>
public class CerrarAccesoSoporteTests
{
    private sealed class Registros : IRegistroActividadSoporteRepository
    {
        public List<(RegistroActividadSoporte Registro, Guid? Ambito)> Lista { get; } = [];

        public void Agregar(RegistroActividadSoporte registro) => Lista.Add((registro, AmbitoTenantExplicito.TenantIdActual));

        public Task<IReadOnlyList<RegistroActividadSoporte>> ObtenerPorDelegacionAsync(
            Guid delegacionTenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RegistroActividadSoporte>>(
                Lista.Select(r => r.Registro).Where(r => r.DelegacionTenantId == delegacionTenantId).ToList());
    }

    private readonly DelegacionTenantRepositorioFalso _delegaciones = new();
    private readonly AsignacionOperadorDelegadoRepositorioFalso _asignaciones = new();
    private readonly TenantsQueryContextFalso _tenants = new();
    private readonly Registros _registros = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly Tenant _plataforma = Plataforma("TALVEG");
    private readonly Tenant _otraPlataforma = Plataforma("Otra organización de plataforma");
    private readonly Tenant _objetivo = new("Organización Norte");
    private readonly Guid _operador = Guid.NewGuid();
    private readonly DelegacionTenant _soporte;
    private readonly AsignacionOperadorDelegado _suya;
    private readonly AsignacionOperadorDelegado _deOtro;

    private static Tenant Plataforma(string nombre)
    {
        var tenant = new Tenant(nombre);
        tenant.MarcarComoPlataforma();
        return tenant;
    }

    public CerrarAccesoSoporteTests()
    {
        _tenants.ListaTenants.AddRange([_plataforma, _otraPlataforma, _objetivo]);
        _soporte = DelegacionTenant.ParaSoporte(_plataforma.Id, _objetivo.Id);
        var ahora = DateTime.UtcNow;
        _soporte.ActivarParaSoporte("Revisar una incidencia", ahora.AddHours(1), ahora);
        _delegaciones.Agregar(_soporte);
        _suya = new AsignacionOperadorDelegado(_soporte.Id, _operador, "Administrador");
        _deOtro = new AsignacionOperadorDelegado(_soporte.Id, Guid.NewGuid(), "Administrador");
        _asignaciones.Asignaciones.AddRange([_suya, _deOtro]);
    }

    private Task<Result> Cerrar(Guid delegacion, Guid? tenantOrigen, bool conUsuario = true) =>
        new CerrarAccesoSoporteCommandHandler(
            _delegaciones, _asignaciones, _tenants, _registros,
            new CurrentUserServiceFalso(conUsuario ? _operador : null, "Administrador", tenantOrigen), _unitOfWork, new TransaccionDeComandoFalsa())
            .Handle(new CerrarAccesoSoporteCommand(delegacion), CancellationToken.None);

    private void SigueAbierto()
    {
        _soporte.EstaVigente(DateTime.UtcNow).Should().BeTrue();
        _asignaciones.Asignaciones.Should().Equal(_suya, _deOtro);
        _registros.Lista.Should().BeEmpty();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Desde_otro_Tenant_o_sin_el_responde_como_una_delegacion_inexistente_y_el_acceso_sigue_como_estaba()
    {
        var inexistente = (await Cerrar(Guid.NewGuid(), _plataforma.Id)).Error;
        inexistente.Codigo.Should().Be("DelegacionTenant.NoEncontrada");

        (await Cerrar(_soporte.Id, _objetivo.Id)).Error.Should().Be(inexistente, "el Tenant objetivo no es el que abrió el acceso");
        (await Cerrar(_soporte.Id, _otraPlataforma.Id)).Error.Should().Be(inexistente, "ser de plataforma no basta: la delegación es de otro");
        (await Cerrar(_soporte.Id, null)).Error.Should().Be(inexistente);

        SigueAbierto();
    }

    [Fact]
    public async Task Una_delegacion_que_no_es_de_soporte_no_se_cierra_por_aqui()
    {
        var operacion = new DelegacionTenant(_plataforma.Id, _objetivo.Id);
        _delegaciones.Agregar(operacion);
        var activaAntes = operacion.Activa;

        (await Cerrar(operacion.Id, _plataforma.Id)).Error.Codigo.Should().Be("DelegacionTenant.NoEncontrada");

        operacion.Activa.Should().Be(activaAntes);
        operacion.Revocaciones.Should().Be(0);
        SigueAbierto();
    }

    [Fact]
    public async Task Sin_usuario_identificado_no_se_cierra()
    {
        (await Cerrar(_soporte.Id, _plataforma.Id, conUsuario: false)).Error.Codigo.Should().Be("Soporte.SinUsuario");

        SigueAbierto();
    }

    [Fact]
    public async Task El_cierre_corta_el_acceso_retira_todas_sus_asignaciones_y_lo_registra_en_el_Tenant_objetivo()
    {
        (await Cerrar(_soporte.Id, _plataforma.Id)).EsExitoso.Should().BeTrue();

        _soporte.Activa.Should().BeFalse();
        _asignaciones.Asignaciones.Should().BeEmpty("cerrar retira todas las filas vivas del acceso, no solo la de quien cierra");
        var (registro, ambito) = _registros.Lista.Should().ContainSingle().Subject;
        ambito.Should().Be(_objetivo.Id, "el registro pertenece al Tenant objetivo");
        (registro.UsuarioSoporteId, registro.DelegacionTenantId, registro.Tipo)
            .Should().Be((_operador, (Guid?)_soporte.Id, TipoActividadSoporte.AccesoRevocado));
        _unitOfWork.VecesGuardado.Should().Be(1);
        AmbitoTenantExplicito.TenantIdActual.Should().BeNull("el ámbito se cierra al terminar");
    }
}
