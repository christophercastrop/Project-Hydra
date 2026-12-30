using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class ConservaDudaDePropiaActividadTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new ConservaDudaDePropiaActividad();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("IS DISTINCT FROM 'NoLoSe'").And.Contain("IF p_aceptar AND EXISTS")
            .And.Contain("RETURN 'PropiaActividadPendiente'").And.NotContain("GRANT EXECUTE");
        baja.Should().Contain("DROP CONSTRAINT").And.Contain("DROP TRIGGER");
    }
}
