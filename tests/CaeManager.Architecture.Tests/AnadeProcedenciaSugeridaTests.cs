using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class AnadeProcedenciaSugeridaTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new AnadeProcedenciaSugerida();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("character varying(64)").And.NotContain("DEFAULT").And.NotContain("GRANT");
        baja.Should().Contain("DROP COLUMN \"HuellaFuentesMacro\"");
    }
}
