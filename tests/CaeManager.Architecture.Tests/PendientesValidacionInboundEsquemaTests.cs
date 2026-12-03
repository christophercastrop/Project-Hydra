using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de la migración B-21b (índice de documentos por validar del Tenant TCE; IN-D7 y D-4) sin base de datos: lo que una
/// revisión podría romper sin ponerla en rojo en local. El comportamiento bajo <c>cae_app_runtime</c> (RLS con dos Tenants
/// TCE, privilegios, disparador, unicidad) lo prueba <c>PendientesValidacionInboundBajoRuntimeTests</c> en CI.
/// </summary>
public class PendientesValidacionInboundEsquemaTests
{
    private const string Pendientes = "public.\"PendientesValidacionInbound\"";
    private const string FiltroPendiente = "\"Estado\" = 'PendienteDeVeredicto'";

    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static CreateTableOperation Tabla =>
        new AnadeIndicePendientesValidacionInbound().UpOperations.OfType<CreateTableOperation>()
            .Single(t => t.Name == "PendientesValidacionInbound");

    private static string CuerpoDisparador
    {
        get
        {
            var sql = AnadeIndicePendientesValidacionInbound.TablaPendientes;
            var inicio = sql.IndexOf("FUNCTION public.pendiente_validacion_inbound_solo_avanza()", StringComparison.Ordinal);
            inicio.Should().BeGreaterThan(-1);
            return sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)];
        }
    }

    [Fact]
    public void El_indice_es_del_Tenant_TCE_con_RLS_forzada_y_una_sola_politica()
    {
        // Mata: quitar ENABLE o FORCE, cambiar la política o añadir otra que deje ver la fila a otro Tenant.
        var normalizado = Normalizar(AnadeIndicePendientesValidacionInbound.TablaPendientes);

        normalizado.Should().Contain($"ALTER TABLE {Pendientes} ENABLE ROW LEVEL SECURITY;")
            .And.Contain($"ALTER TABLE ONLY {Pendientes} FORCE ROW LEVEL SECURITY;")
            .And.Contain($"CREATE POLICY aislamiento_tenant ON {Pendientes} " +
                         "USING (\"TenantId\" = (SELECT public.app_ctx_tenant_id())) " +
                         "WITH CHECK (\"TenantId\" = (SELECT public.app_ctx_tenant_id()));")
            .And.Contain($"REVOKE ALL ON TABLE {Pendientes} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain($"GRANT SELECT ON TABLE {Pendientes} TO cae_app_soporte;");
        Regex.Matches(normalizado, @"CREATE POLICY ").Should().ContainSingle();
    }

    [Fact]
    public void El_runtime_lee_indexa_y_resuelve_pero_no_borra_ni_reescribe_la_procedencia()
    {
        // Mata: dar DELETE, ampliar el UPDATE más allá de Estado y ResueltoEnUtc o dar algo a aprovisionamiento.
        var normalizado = Normalizar(AnadeIndicePendientesValidacionInbound.TablaPendientes);

        normalizado.Should().Contain($"GRANT SELECT, INSERT ON TABLE {Pendientes} TO cae_app_runtime;")
            .And.Contain($"GRANT UPDATE (\"Estado\", \"ResueltoEnUtc\") ON TABLE {Pendientes} TO cae_app_runtime;")
            .And.Contain($"CREATE TRIGGER \"TR_PendientesValidacionInbound_SoloAvanza\" BEFORE INSERT OR UPDATE ON {Pendientes}");
        Regex.Matches(normalizado, @"GRANT [^;]*(DELETE|TRUNCATE|ALL)").Should().BeEmpty("el índice no se borra: se resuelve");
        Regex.Matches(normalizado, @"GRANT [^;]* TO cae_app_aprovisionamiento").Should().BeEmpty();
        Regex.Matches(normalizado, @"GRANT ").Should().HaveCount(3);
        normalizado.Should().NotContain("SECURITY DEFINER").And.NotContain("GRANT EXECUTE");
    }

    [Fact]
    public void El_disparador_no_es_SECURITY_DEFINER_fija_el_search_path_y_protege_toda_columna_que_no_sea_la_salida()
    {
        // Mata: quitar del disparador la comparación de una columna, o añadir una columna a la tabla sin protegerla.
        var cuerpo = Normalizar(CuerpoDisparador);

        cuerpo.Should().NotContain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("IF NEW.\"Estado\" IS DISTINCT FROM 'PendienteDeVeredicto' OR NEW.\"ResueltoEnUtc\" IS NOT NULL THEN")
            .And.Contain("IF OLD.\"Estado\" IS DISTINCT FROM 'PendienteDeVeredicto' THEN");
        foreach (var columna in Tabla.Columns.Select(c => c.Name).Except(["Estado", "ResueltoEnUtc"]))
            cuerpo.Should().Contain($"NEW.\"{columna}\" IS DISTINCT FROM OLD.\"{columna}\"", columna);
    }

    [Fact]
    public void El_indice_solo_guarda_ids_instantes_y_estado()
    {
        // Mata: añadir una columna de archivo, de texto libre, de nombre o de fecha del Documento (D-4: solo metadatos).
        var tabla = Tabla;

        tabla.Columns.Select(c => c.Name).Should().BeEquivalentTo(
            ["Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TrabajadorOrigenId",
             "TipoDocumentoId", "IndexadoEnUtc", "Estado", "ResueltoEnUtc"]);
        tabla.Columns.Where(c => c.ClrType == typeof(string)).Should().ContainSingle()
            .Which.Name.Should().Be("Estado");
        tabla.CheckConstraints.Should().Contain(c => c.Name == "CK_PendientesValidacionInbound_Estado"
            && c.Sql == "\"Estado\" IN ('PendienteDeVeredicto', 'ConVeredicto', 'Retirado')");
        tabla.CheckConstraints.Should().Contain(c => c.Name == "CK_PendientesValidacionInbound_OrigenEnOtroTenant");
        tabla.ForeignKeys.Should().HaveCount(2).And.OnlyContain(f => f.Columns[0] == "TenantId" && f.PrincipalColumns![0] == "TenantId",
            "el contrato y el tipo son siempre del propio Tenant TCE");
    }

    [Fact]
    public void La_unicidad_y_las_dos_lecturas_tienen_su_indice_filtrado_a_las_pendientes()
    {
        // Mata: quitar la unicidad que hace idempotente al escritor, o cambiar columnas o filtro de los índices de lectura.
        var indices = new AnadeIndicePendientesValidacionInbound().UpOperations.OfType<CreateIndexOperation>().ToList();

        indices.Should().ContainSingle(i => i.Name == "IX_PendientesValidacionInbound_UnaPendiente" && i.IsUnique
            && i.Filter == FiltroPendiente
            && i.Columns.SequenceEqual(new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId" }));
        indices.Should().ContainSingle(i => i.Name == "IX_PendientesValidacionInbound_Selector" && !i.IsUnique
            && i.Filter == FiltroPendiente
            && i.Columns.SequenceEqual(new[] { "TenantId", "ContratoAccesoId", "TrabajadorOrigenId", "TipoDocumentoId" }));
        indices.Should().ContainSingle(i => i.Name == "IX_PendientesValidacionInbound_Cola" && !i.IsUnique
            && i.Filter == FiltroPendiente
            && i.Columns.SequenceEqual(new[] { "TenantId", "IndexadoEnUtc", "Id" }));
    }

    [Fact]
    public void El_Down_se_niega_primero_si_hay_filas_y_ninguna_SQL_usa_gen_random_uuid_ni_el_GUC_suelto()
    {
        // Mata: un Down que borre entradas sin avisar (el reclamo volvería a pedir lo ya subido, IN-D7), o un id que no sea v7.
        var down = new AnadeIndicePendientesValidacionInbound().DownOperations;
        down.First().Should().BeOfType<SqlOperation>()
            .Which.Sql.Should().Be(AnadeIndicePendientesValidacionInbound.NegarDownConDatos);
        AnadeIndicePendientesValidacionInbound.NegarDownConDatos.Should()
            .Contain($"LOCK TABLE {Pendientes} IN SHARE ROW EXCLUSIVE MODE;")
            .And.Contain($"IF EXISTS (SELECT 1 FROM {Pendientes}) THEN");

        var todo = AnadeIndicePendientesValidacionInbound.TablaPendientes + AnadeIndicePendientesValidacionInbound.QuitaDisparador;
        todo.Should().NotContain("gen_random_uuid").And.NotContain("current_setting(");
        AnadeIndicePendientesValidacionInbound.QuitaDisparador.Should()
            .Contain("DROP FUNCTION public.pendiente_validacion_inbound_solo_avanza();");
    }
}
