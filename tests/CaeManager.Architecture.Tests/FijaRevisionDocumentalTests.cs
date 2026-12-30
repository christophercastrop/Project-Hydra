using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class FijaRevisionDocumentalTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new FijaRevisionDocumental();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("BETWEEN 0 AND 255").And.Contain("IS DISTINCT FROM NEW").And.Contain("IS NOT DISTINCT FROM NEW")
            .And.Contain("SECURITY INVOKER").And.Contain("CK_VeredictosInbound_Revision");
        baja.Should().Contain("DROP FUNCTION public.conserva_revision_documental");
    }
}
