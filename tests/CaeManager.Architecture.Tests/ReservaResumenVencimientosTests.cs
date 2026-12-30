using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class ReservaResumenVencimientosTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new ReservaResumenVencimientos();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("FORCE ROW LEVEL SECURITY").And.Contain("WITH CHECK")
            .And.Contain("UPDATE (\"Confirmada\", \"Reintentable\")").And.Contain("CREATE UNIQUE INDEX");
        baja.Should().Contain("DROP TABLE");
    }
}
