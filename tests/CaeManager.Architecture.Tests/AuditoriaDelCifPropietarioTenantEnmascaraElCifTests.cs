using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Lo que <c>AuditoriaInterceptor</c> copia a <c>RegistrosAuditoria</c> de <c>CifsPropietarioTenant</c> (punto 16 de su
/// comentario de clase, DN-1). Ningún rol de la aplicación lee esa tabla, y <c>RegistrosAuditoria</c> la leen
/// <c>cae_app_soporte</c>, <c>cae_app_aprovisionamiento</c>, <c>/auditoria</c> y la exportación completa: si el registro
/// copiara el CIF, sería una vía de lectura que la tabla niega. Ejecuta el constructor real de registros sobre un
/// <c>ChangeTracker</c> sin conexión, como <see cref="AuditoriaDeIdentidadEnmascaraSecretosTests"/>; el registro que deja el
/// comando de plataforma contra PostgreSQL lo fija <c>LimiteTenantTecBajoRuntimeTests</c> en la suite de integración.
/// </summary>
public class AuditoriaDelCifPropietarioTenantEnmascaraElCifTests
{
    private const string Cif = "B12345674";

    [Fact]
    public void Declarar_el_CIF_del_Tenant_propietario_deja_el_registro_sin_el_CIF_en_claro()
    {
        var tenantId = Guid.NewGuid();
        using var contexto = CrearContexto(tenantId);
        contexto.CifsPropietarioTenant.Add(CifPropietarioTenant.Declarar(tenantId, Cif));

        var registro = Registros(contexto).Should().ContainSingle().Subject;

        registro.EntidadTipo.Should().Be(nameof(CifPropietarioTenant), "control positivo: la declaración se audita");
        registro.Accion.Should().Be("Creado");
        registro.DatosDespues.Should().NotContain(Cif).And.Contain("***");
        registro.DatosDespues.Should().Contain(nameof(CifPropietarioTenant.Cif), "el registro dice qué campo se declaró");
        registro.DatosDespues.Should().Contain(tenantId.ToString(), "y de qué Tenant");
    }

    [Fact]
    public void Borrar_la_fila_tampoco_copia_el_CIF_en_los_datos_anteriores()
    {
        var tenantId = Guid.NewGuid();
        using var contexto = CrearContexto(tenantId);
        var fila = CifPropietarioTenant.Declarar(tenantId, Cif);
        contexto.Attach(fila);
        contexto.Remove(fila);

        var registro = Registros(contexto).Should().ContainSingle().Subject;

        registro.Accion.Should().Be("Eliminado");
        registro.DatosAntes.Should().NotContain(Cif).And.Contain("***");
    }

    private static List<RegistroAuditoria> Registros(CaeManagerDbContext contexto)
    {
        var metodo = typeof(AuditoriaInterceptor).GetMethod("ConstruirRegistros", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (List<RegistroAuditoria>)metodo.Invoke(null, [contexto, ActorAuditoria.Normal(Guid.NewGuid())])!;
    }

    private static CaeManagerDbContext CrearContexto(Guid tenantId) => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x").Options,
        new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = tenantId });
}
