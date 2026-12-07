using CaeManager.Application.EstadoMaterializado;
using CaeManager.Infrastructure.EstadoMaterializado;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests.EstadoMaterializado;

/// <summary>
/// El ámbito «sin recálculo» del estado materializado va por <c>AsyncLocal</c>. Cerrarlo dentro de un método <c>async</c>
/// solo lo cierra en el contexto de ese método: el arranque (del que heredan los servicios de fondo) seguiría con el ámbito
/// abierto y el detector encolaría Tenants enteros en vez de recalcular en línea.
/// </summary>
public class EncoladoTrasAmbitoSinRecalculoTests
{
    [Fact]
    public async Task Si_falla_el_encolado_registra_el_tenant_propietario_sin_la_excepcion()
    {
        const string direccionPersonal = "persona@ejemplo.test";
        var tenantId = Guid.NewGuid();
        var registro = new RegistroQueCapturaTodo<EncoladoTrasAmbitoSinRecalculoTests>();
        using var servicios = new ServiceCollection()
            .AddScoped<CaeManagerDbContext>(_ => throw new IOException($"No se pudo encolar el cambio de {direccionPersonal}."))
            .BuildServiceProvider();
        var ambito = AmbitoSinRecalculoEstado.Abrir($"Cambio de {direccionPersonal}");
        AmbitoSinRecalculoEstado.AnotarTenants([tenantId]);

        await EncoladoTrasAmbitoSinRecalculo.CerrarYEncolarAsync(
            ambito, servicios.GetRequiredService<IServiceScopeFactory>(), registro);

        Assert.False(AmbitoSinRecalculoEstado.Activo);
        registro.DebeEstarLimpioDeDatosPersonales(direccionPersonal);
        var error = registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which;
        error.Contenido.Should().Contain($"Estado materializado: no se pudo encolar el Tenant propietario {tenantId} al cerrar el ámbito sin recálculo.")
            .And.Contain($"TenantId={tenantId}").And.Contain("Diagnostico=IOException");
    }

    [Fact]
    public async Task Cerrar_y_encolar_cierra_el_ambito_tambien_para_quien_lo_abrio()
    {
        var ambito = AmbitoSinRecalculoEstado.Abrir("prueba del cierre");
        Assert.True(AmbitoSinRecalculoEstado.Activo);

        // Sin Tenants tocados no abre ningún ámbito de servicios ni toca la base.
        using var servicios = new ServiceCollection().BuildServiceProvider();
        await EncoladoTrasAmbitoSinRecalculo.CerrarYEncolarAsync(
            ambito, servicios.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance);

        Assert.False(AmbitoSinRecalculoEstado.Activo);
    }
}
