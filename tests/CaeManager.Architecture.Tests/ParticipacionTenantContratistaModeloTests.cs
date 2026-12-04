using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// IN-44, parte 2c1, sin base de datos: el Tenant de la Empresa contratista (Tenant TEC) de una participación se envía al
/// insertarla y nunca al actualizarla. El dominio lo refleja en las participaciones cargadas al vincular el contrato, pero en
/// la base esa columna solo la copia <c>TR_ContratosAcceso_CopiaTenantContratista</c>. El caso bajo runtime no distingue esta
/// configuración (EF ordena antes la orden del contrato y el disparador admite reescribir el mismo valor): la fija este test.
/// </summary>
public class ParticipacionTenantContratistaModeloTests
{
    [Fact]
    public void El_Tenant_TEC_de_la_participacion_se_envia_al_insertar_y_se_ignora_al_actualizar()
    {
        using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x").Options,
            new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });

        var propiedad = contexto.Model.FindEntityType(typeof(ParticipacionContratoAcceso))!
            .FindProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!;

        propiedad.GetBeforeSaveBehavior().Should().Be(PropertySaveBehavior.Save, "el disparador de la parte 2b1 comprueba el valor al insertar");
        propiedad.GetAfterSaveBehavior().Should().Be(PropertySaveBehavior.Ignore, "al actualizar lo copia la base desde el contrato");
    }
}
