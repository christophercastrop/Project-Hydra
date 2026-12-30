using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class NormalizaIdentidadYProyectaRetiradaTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new NormalizaIdentidadYProyectaRetirada();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("Retirada").And.Contain("DROP FUNCTION public.app_inbound_tce_trabajadores_del_contrato")
            .And.Contain("FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento").And.NotContain("CASCADE");
        baja.Should().Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tce_trabajadores_del_contrato");
    }
}
