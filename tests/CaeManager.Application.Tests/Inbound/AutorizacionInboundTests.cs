using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Operaciones;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Application.Tests.Inbound;

/// <summary>
/// La matriz de capacidades de <see cref="AutorizacionInbound"/> (B-03), con las decisiones de Chris del 2026-11-16: el
/// Administrador del Tenant TCE valida y solo gestiona y gobierna sin cobertura de Gestor CAE. Los perfiles de organización del
/// Operador CAE externo con papel Inbound entran sin Asignación de Cartera; Consulta solo lee; el lado del Tenant TEC es
/// de su Administrador, en su Tenant o con papel Outbound (DN-2). Todo lo demás falla cerrado.
/// </summary>
public class AutorizacionInboundTests
{
    private sealed record Propietario(Guid? TenantId) : ITenantActual;

    private sealed class Cobertura(Guid propietario) : ICoberturaGestionInbound
    {
        public bool ConGestor { get; set; }
        public Task<bool> HayGestorAsync(Guid propietarioTenantId, DateTime ahora, CancellationToken ct)
        {
            propietarioTenantId.Should().Be(propietario);
            return Task.FromResult(ConGestor);
        }
    }

    [Fact]
    public async Task El_registro_de_produccion_resuelve_la_cobertura_del_Tenant_propietario_y_no_la_matriz_aislada()
    {
        var id = Guid.NewGuid();
        var cobertura = new Cobertura(id) { ConGestor = true };
        var servicios = new ServiceCollection().AddApplication();
        servicios.AddSingleton<ICurrentUserService>(new Usuario(Admin, PapelActivo.TenantDeOrigen, id));
        servicios.AddSingleton<ITenantActual>(new Propietario(id));
        servicios.AddSingleton<ICoberturaGestionInbound>(cobertura);
        servicios.AddSingleton(TimeProvider.System);
        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        var puerta = ambito.ServiceProvider.GetRequiredService<IAutorizacionInbound>();
        (await puerta.TieneAsync(CapacidadInbound.GestionarInbound, default)).Should().BeFalse();
        (await puerta.TieneAsync(CapacidadInbound.GobernarInbound, default)).Should().BeFalse();
        (await puerta.TieneAsync(CapacidadInbound.LeerInbound, default)).Should().BeTrue();
        (await puerta.TieneAsync(CapacidadInbound.ValidarInbound, default)).Should().BeTrue();
        cobertura.ConGestor = false;
        (await puerta.TieneAsync(CapacidadInbound.GestionarInbound, default)).Should().BeTrue();
    }

    [Fact]
    public async Task La_cobertura_se_relee_en_cada_permiso_sin_afectar_a_la_Empresa_contratista_ni_al_Operador_CAE()
    {
        var id = Guid.NewGuid();
        var cobertura = new Cobertura(id);
        var usuario = new Usuario(Admin, PapelActivo.TenantDeOrigen, id);
        var puerta = new AutorizacionInboundConCobertura(usuario, new Propietario(id), cobertura, TimeProvider.System);
        (await puerta.TieneAsync(CapacidadInbound.GestionarInbound, default)).Should().BeTrue();
        cobertura.ConGestor = true;
        (await puerta.TieneAsync(CapacidadInbound.GestionarInbound, default)).Should().BeFalse();
        (await puerta.TieneAsync(CapacidadInbound.GobernarInbound, default)).Should().BeFalse();
        (await puerta.TieneAsync(CapacidadInbound.ParticipanteTec, default)).Should().BeTrue();
        (await puerta.TieneAsync(CapacidadInbound.ControlarAcceso, default)).Should().BeTrue();
        var externa = new AutorizacionInboundConCobertura(new Usuario(Admin, PapelActivo.Inbound), new Propietario(id), cobertura, TimeProvider.System);
        (await externa.TieneAsync(CapacidadInbound.GestionarInbound, default)).Should().BeTrue();
        cobertura.ConGestor = false;
        (await puerta.TieneAsync(CapacidadInbound.GobernarInbound, default)).Should().BeTrue();
        var otro = new AutorizacionInboundConCobertura(usuario, new Propietario(Guid.NewGuid()), cobertura, TimeProvider.System);
        (await otro.TieneAsync(CapacidadInbound.GestionarInbound, default)).Should().BeFalse();
    }

    [Theory]
    [InlineData(CapacidadInbound.GestionarInbound)]
    [InlineData(CapacidadInbound.GobernarInbound)]
    public async Task Dos_identificadores_vacios_no_acreditan_al_Administrador_del_Tenant_propietario(CapacidadInbound capacidad)
    {
        var usuario = new Usuario(Admin, PapelActivo.TenantDeOrigen, Guid.Empty);
        var puerta = new AutorizacionInboundConCobertura(
            usuario, new Propietario(Guid.Empty), new Cobertura(Guid.Empty), TimeProvider.System);

        (await puerta.TieneAsync(capacidad, default)).Should().BeFalse();
    }

    [Fact]
    public async Task La_cobertura_del_Gestor_CAE_no_le_impide_gestionar_ni_le_concede_el_gobierno()
    {
        var id = Guid.NewGuid();
        var usuario = new Usuario("GestorCae", PapelActivo.TenantDeOrigen, id);
        var cobertura = new Cobertura(id) { ConGestor = true };
        var puerta = new AutorizacionInboundConCobertura(usuario, new Propietario(id), cobertura, TimeProvider.System);

        (await puerta.TieneAsync(CapacidadInbound.GestionarInbound, default)).Should().BeTrue();
        (await puerta.TieneAsync(CapacidadInbound.GobernarInbound, default)).Should().BeFalse();
    }

    private const string Admin = "Administrador";

    private sealed class Usuario(string? rol, PapelActivo papel, Guid? origen = null) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(origen ?? Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private static Task<bool> Tiene(CapacidadInbound capacidad, string? rol, PapelActivo papel) =>
        new AutorizacionInbound(new Usuario(rol, papel)).TieneAsync(capacidad, default);

    public static TheoryData<CapacidadInbound, string?, PapelActivo, bool> Matriz()
    {
        var datos = new TheoryData<CapacidadInbound, string?, PapelActivo, bool>();
        var escriben = new[] { Admin, "DireccionCae", "CoordinadorCae", "GestorCae" };
        foreach (var papel in new[] { PapelActivo.TenantDeOrigen, PapelActivo.Inbound })
        {
            foreach (var rol in escriben)
            {
                datos.Add(CapacidadInbound.LeerInbound, rol, papel, true);
                datos.Add(CapacidadInbound.GestionarInbound, rol, papel, true);
                datos.Add(CapacidadInbound.ValidarInbound, rol, papel, true);
            }

            datos.Add(CapacidadInbound.LeerInbound, "Consulta", papel, true);
            datos.Add(CapacidadInbound.GestionarInbound, "Consulta", papel, false);
            datos.Add(CapacidadInbound.ValidarInbound, "Consulta", papel, false);
            datos.Add(CapacidadInbound.LeerInbound, "Cliente", papel, false);
            datos.Add(CapacidadInbound.GestionarInbound, "Cliente", papel, false);
            datos.Add(CapacidadInbound.LeerInbound, null, papel, false);
        }

        // Control de acceso (AF-01): la portería. La tienen el rol «ControlAcceso» y los roles con escritura, del lado del Tenant
        // TCE; el rol de portería no lee, no gestiona, no valida ni gobierna.
        foreach (var papel in new[] { PapelActivo.TenantDeOrigen, PapelActivo.Inbound })
        {
            foreach (var rol in escriben)
                datos.Add(CapacidadInbound.ControlarAcceso, rol, papel, true);

            datos.Add(CapacidadInbound.ControlarAcceso, "ControlAcceso", papel, true);
            datos.Add(CapacidadInbound.LeerInbound, "ControlAcceso", papel, false);
            datos.Add(CapacidadInbound.GestionarInbound, "ControlAcceso", papel, false);
            datos.Add(CapacidadInbound.ValidarInbound, "ControlAcceso", papel, false);
            datos.Add(CapacidadInbound.GobernarInbound, "ControlAcceso", papel, false);
            datos.Add(CapacidadInbound.ParticipanteTec, "ControlAcceso", papel, false);
            datos.Add(CapacidadInbound.ControlarAcceso, "Consulta", papel, false);
            datos.Add(CapacidadInbound.ControlarAcceso, "Cliente", papel, false);
            datos.Add(CapacidadInbound.ControlarAcceso, null, papel, false);
        }

        foreach (var papel in new[] { PapelActivo.Outbound, PapelActivo.SinPapel, PapelActivo.OperacionQueYaNoAutoriza })
        {
            datos.Add(CapacidadInbound.ControlarAcceso, "ControlAcceso", papel, false);
            datos.Add(CapacidadInbound.ControlarAcceso, Admin, papel, false);
        }

        // El lado del Tenant TCE no se opera con papel Outbound, sin papel ni con una operación que ya no autoriza.
        foreach (var papel in new[] { PapelActivo.Outbound, PapelActivo.SinPapel, PapelActivo.OperacionQueYaNoAutoriza })
        {
            datos.Add(CapacidadInbound.LeerInbound, Admin, papel, false);
            datos.Add(CapacidadInbound.GestionarInbound, Admin, papel, false);
            datos.Add(CapacidadInbound.ValidarInbound, "GestorCae", papel, false);
            datos.Add(CapacidadInbound.GobernarInbound, Admin, papel, false);
        }

        // Gobierno: solo el Administrador, en su propio Tenant; nunca el Operador CAE externo con papel Inbound.
        datos.Add(CapacidadInbound.GobernarInbound, Admin, PapelActivo.TenantDeOrigen, true);
        datos.Add(CapacidadInbound.GobernarInbound, Admin, PapelActivo.Inbound, false);
        datos.Add(CapacidadInbound.GobernarInbound, "DireccionCae", PapelActivo.TenantDeOrigen, false);
        datos.Add(CapacidadInbound.GobernarInbound, "GestorCae", PapelActivo.TenantDeOrigen, false);

        // Lado del Tenant TEC: su Administrador, en su Tenant o como Operador CAE externo que lo opera en Outbound.
        datos.Add(CapacidadInbound.ParticipanteTec, Admin, PapelActivo.TenantDeOrigen, true);
        datos.Add(CapacidadInbound.ParticipanteTec, Admin, PapelActivo.Outbound, true);
        datos.Add(CapacidadInbound.ParticipanteTec, Admin, PapelActivo.Inbound, false);
        datos.Add(CapacidadInbound.ParticipanteTec, Admin, PapelActivo.SinPapel, false);
        datos.Add(CapacidadInbound.ParticipanteTec, Admin, PapelActivo.OperacionQueYaNoAutoriza, false);
        datos.Add(CapacidadInbound.ParticipanteTec, "GestorCae", PapelActivo.TenantDeOrigen, false);
        datos.Add(CapacidadInbound.ParticipanteTec, "Consulta", PapelActivo.TenantDeOrigen, false);
        return datos;
    }

    [Theory]
    [MemberData(nameof(Matriz))]
    public async Task Cada_capacidad_segun_el_rol_y_el_papel(CapacidadInbound capacidad, string? rol, PapelActivo papel, bool esperado)
    {
        (await Tiene(capacidad, rol, papel)).Should().Be(esperado);
    }

    [Fact]
    public async Task Una_capacidad_desconocida_falla_cerrada()
    {
        (await Tiene((CapacidadInbound)99, Admin, PapelActivo.TenantDeOrigen)).Should().BeFalse();
    }

    [Fact]
    public async Task Sin_papel_conocido_ninguna_capacidad()
    {
        // La implementación por defecto de ICurrentUserService responde SinPapel.
        var autorizacion = new AutorizacionInbound(new SinPapelConocido());

        foreach (var capacidad in Enum.GetValues<CapacidadInbound>())
            (await autorizacion.TieneAsync(capacidad, default)).Should().BeFalse(capacidad.ToString());
    }

    private sealed class SinPapelConocido : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Admin);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(Admin);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
