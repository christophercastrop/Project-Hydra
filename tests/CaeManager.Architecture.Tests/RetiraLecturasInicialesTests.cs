using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class RetiraLecturasInicialesTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new RetiraLecturasIniciales();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("REVOKE EXECUTE").And.NotContain("DROP").And.NotContain("_v2").And.NotContain("_v3");
        baja.Should().Contain("GRANT EXECUTE").And.NotContain("PUBLIC").And.NotContain("cae_app_soporte");
    }
}
