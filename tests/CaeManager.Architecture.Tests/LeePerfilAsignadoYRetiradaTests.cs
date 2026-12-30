using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class LeePerfilAsignadoYRetiradaTests
{
    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new LeePerfilAsignadoYRetirada();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path").And.Contain("REVOKE ALL")
             .And.Contain("GRANT EXECUTE ON FUNCTION public.app_inbound_perfil_asignado").And.Contain("TO cae_app_runtime");
        alta.Should().Contain("ax.\"RetiradaEnUtc\" IS NULL").And.Contain("ax.\"Estado\"='Confirmada'")
            .And.Contain("ON NOT corregido.\"Retirada\"").And.Contain("perfil.asignacion");
        baja.Should().Contain("DROP FUNCTION public.app_inbound_perfil_asignado");
    }
}
