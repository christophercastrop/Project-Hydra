using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class ConservaIdiomaYContenidoReclamacionTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new ConservaIdiomaYContenidoReclamacion();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("integer NOT NULL DEFAULT 0").And.Contain("REVOKE SELECT ON TABLE")
            .And.Contain("GRANT SELECT (").And.NotContain("GRANT SELECT ON TABLE");
        baja.IndexOf("DROP COLUMN", StringComparison.Ordinal).Should().BeLessThan(baja.IndexOf("GRANT", StringComparison.Ordinal));
    }
}
