using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class IdentificaAltaDeContratoTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new IdentificaAltaDeContrato();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("CREATE UNIQUE INDEX").And.Contain("WHERE \"OperacionAltaId\" IS NOT NULL")
            .And.NotContain("EstaEliminado").And.NotContain("UPDATE ").And.NotContain("GRANT");
        baja.Should().Contain("DROP INDEX").And.Contain("DROP COLUMN \"PosicionAlta\"");
    }
}
