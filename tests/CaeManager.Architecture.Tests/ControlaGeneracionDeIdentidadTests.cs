using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

public class ControlaGeneracionDeIdentidadTests
{
    [Fact]
    public void La_generacion_condiciona_la_disponibilidad_sin_ocultar_la_fila_y_el_Down_restaura_el_carne()
    {
        var anterior = LimitaAccesoALaParticipacionDeLaEmpleadora.CredencialesConEmpleadoraEnElContrato;
        var cambio = new ControlaGeneracionDeIdentidad();
        var alta = AplicarCambiosDelCarne(anterior, cambio.UpOperations);

        var partes = alta.Split("AS disponible", StringSplitOptions.None);
        partes.Should().HaveCount(2);
        partes[0].Should().Contain("GeneracionesIdentidad").And.Contain("GeneracionesCarne")
            .And.Contain("t.\"FechaBajaEmpresa\" >= v_hoy");
        partes[1].Should().NotContain("GeneracionesIdentidad").And.NotContain("GeneracionesCarne")
            .And.NotContain("FechaBajaEmpresa").And.Contain("ColaRevisionIdentidad");
        AplicarCambiosDelCarne(alta, cambio.DownOperations).Should().Be(anterior);
    }

    private static string AplicarCambiosDelCarne(string funcion, IReadOnlyList<MigrationOperation> operaciones)
    {
        const string firma = "'public.app_inbound_tec_credenciales()'::regprocedure";
        var sql = operaciones.OfType<SqlOperation>().Single(o => o.Sql.Contains(firma, StringComparison.Ordinal)).Sql;
        var bloque = sql.Split(firma, StringSplitOptions.None)[1].Split("EXECUTE cuerpo;", StringSplitOptions.None)[0];
        foreach (var paso in bloque.Split("origen := $antes$", StringSplitOptions.None).Skip(1))
        {
            var origen = paso.Split("$antes$", StringSplitOptions.None)[0];
            var destino = paso.Split("$despues$", StringSplitOptions.None)[1];
            funcion.Should().Contain(origen, Exactly.Once());
            funcion = funcion.Replace(origen, destino, StringComparison.Ordinal);
        }

        return funcion;
    }

    [Fact]
    public void Fija_el_contrato_de_ida_y_vuelta()
    {
        var cambio = new ControlaGeneracionDeIdentidad();
        var alta = string.Join("\n", cambio.UpOperations.OfType<SqlOperation>().Select(o => o.Sql));
        var baja = string.Join("\n", cambio.DownOperations.OfType<SqlOperation>().Select(o => o.Sql));
        alta.Should().Contain("FORCE ROW LEVEL SECURITY").And.Contain("FOR SHARE").And.Contain("ON CONFLICT")
            .And.Contain("GRANT UPDATE (\"RevalidacionIdentidad\")").And.NotContain("GRANT SELECT ON TABLE");
        alta.Should().Contain("GRANT SELECT (\"TenantId\",\"EvidenciaId\")").And.Contain("FOR SELECT TO cae_app_runtime");
        alta.Should().Contain("CortesRevisionIdentidad").And.Contain("ColaRevisionIdentidad")
            .And.Contain("NOT ec.\"SoloEstadoActual\"").And.Contain("s.\"Serie\"=cr.\"Serie\"");
        baja.Should().Contain("No se pueden perder ajustes").And.Contain("DROP TRIGGER");
    }
}
