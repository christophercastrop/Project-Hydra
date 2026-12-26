using CaeManager.Domain.Centros;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Todos los contratos de acceso de un Centro son de su Cliente empresarial: lo impone la clave foránea compuesta. La cartera de
/// un Gestor CAE se resuelve por Cliente empresarial, así que ve todos los contratos del Centro o ninguno, y al comprobar un carné
/// obtiene el mismo resultado que la portería, que los cuenta todos (decisión del 2026-12-26). Quien quite esta clave tiene que
/// revisar antes con qué contratos evalúa <c>ComprobadorCredencialEnCentro</c> en la proyección completa.
/// </summary>
public class ContratoAccesoDelClienteDelCentroModeloTests
{
    [Fact]
    public void El_contrato_de_acceso_lleva_el_Cliente_empresarial_de_su_Centro_en_la_clave_foranea()
    {
        using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x").Options,
            new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });

        var claves = contexto.Model.FindEntityType(typeof(ContratoAcceso))!.GetForeignKeys()
            .Where(f => f.PrincipalEntityType.ClrType == typeof(Centro)).ToList();

        var clave = claves.Should().ContainSingle().Subject;
        clave.IsRequired.Should().BeTrue();
        clave.Properties.Select(p => p.Name).Should().Equal(
            "TenantId", nameof(ContratoAcceso.CentroId), nameof(ContratoAcceso.ClienteEmpresarialId));
        clave.PrincipalKey.Properties.Select(p => p.Name).Should().Equal("TenantId", nameof(Centro.Id), nameof(Centro.ClienteId));
    }
}
