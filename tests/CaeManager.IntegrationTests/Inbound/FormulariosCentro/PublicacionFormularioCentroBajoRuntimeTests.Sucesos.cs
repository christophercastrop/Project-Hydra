using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.FormulariosCentro;

public partial class PublicacionFormularioCentroBajoRuntimeTests
{
    [Fact]
    public async Task La_base_contrasta_presencias_y_exige_medidas_resueltas_antes_del_cierre()
    {
        await using var db = Contexto(_tce.Id, _usuario);
        var centro = _requisitos.CentroId!.Value;
        var zona = new ZonaTrabajoCentro(centro, "Muelle", _usuario, DateTime.UtcNow);
        db.Add(zona);
        await db.SaveChangesAsync();
        var hora = DateTime.UtcNow.AddMinutes(-1);
        hora = hora.AddTicks(-(hora.Ticks % 10));

        async Task Rechaza(string restriccion)
        {
            var error = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            error.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be(restriccion);
            db.ChangeTracker.Clear();
        }

        SucesoPreventivoCentro Crear(Guid[] presentes) =>
            new(zona, TipoSucesoPreventivo.Paralizacion, hora, "Derrame", presentes, _usuario, DateTime.UtcNow);
        db.Add(Crear([Guid.NewGuid()]));
        await Rechaza("CK_SucesoPreventivoCentro_Presencias");
        var suceso = Crear([]);
        db.Add(suceso);
        await db.SaveChangesAsync();
        var original = suceso.Version;
        var editable = await db.Set<ZonaTrabajoCentro>().AsTracking().SingleAsync();
        editable.Retirar(_usuario, DateTime.UtcNow);
        await Rechaza("CK_ZonaTrabajoCentro_Vigencia");

        Task<SucesoPreventivoCentro> Leer() =>
            db.Set<SucesoPreventivoCentro>().AsTracking().Include(s => s.Medidas).SingleAsync();
        suceso = await Leer();
        var medida = suceso.AnadirMedida("Retirar material", _usuario, DateTime.UtcNow);
        db.Add(suceso.Medidas.Single());
        await db.SaveChangesAsync();
        suceso.Version.Should().NotBe(original);
        db.Entry(suceso).Property(s => s.CerradoEnUtc).CurrentValue = DateTime.UtcNow;
        db.Entry(suceso).Property(s => s.CerradoPorUsuarioId).CurrentValue = _usuario;
        await Rechaza("CK_SucesoPreventivoCentro_Vigencia");
        suceso = await Leer();
        suceso.ResolverMedida(medida, "Fecha errónea", _usuario, DateTime.UtcNow.AddDays(1));
        await Rechaza("CK_MedidaCorrectoraCentro_Vigencia");
        suceso = await Leer();
        suceso.ResolverMedida(medida, "Retirada verificada", _usuario, DateTime.UtcNow);
        await db.SaveChangesAsync();
        suceso.Cerrar(_usuario, DateTime.UtcNow.AddDays(1));
        await Rechaza("CK_SucesoPreventivoCentro_Vigencia");
        suceso = await Leer();
        suceso.Cerrar(_usuario, DateTime.UtcNow);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await Leer()).CerradoEnUtc.Should().NotBeNull();
        var detalles = await db.RegistrosAuditoria.Where(r => r.EntidadId == suceso.Id || r.EntidadId == medida)
            .Select(r => r.DatosDespues).ToListAsync();
        detalles.Should().NotBeEmpty();
        string.Join(" ", detalles).Should().NotContain("Derrame").And.NotContain("Retirar material").And.NotContain("Retirada verificada");
        await using var ajeno = Contexto(_otro.Id, _ajeno);
        (await ajeno.Set<SucesoPreventivoCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await ajeno.Set<MedidaCorrectoraCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }
}
