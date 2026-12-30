using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class CotejaAsignacionPendienteTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new CotejaAsignacionPendiente();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("ReferenciaEmpleadora").And.Contain("DROP FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2")
            .And.Contain("FROM PUBLIC, cae_app_soporte, cae_app_aprovisionamiento").And.NotContain("CASCADE");
        baja.Should().Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_tce_asignaciones_del_contrato_v2");
    }
}
