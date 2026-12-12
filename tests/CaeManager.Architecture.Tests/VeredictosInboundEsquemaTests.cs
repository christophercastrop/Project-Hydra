using System.Text.RegularExpressions;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Texto de la migración B-22 (veredicto previo a la copia) sin base de datos: lo que una revisión podría romper sin ponerla
/// en rojo en local. El comportamiento bajo <c>cae_app_runtime</c> (RLS con dos Tenants, privilegios, disparador y CHECK) lo
/// prueba <c>VeredictosInboundBajoRuntimeTests</c> en CI.
/// </summary>
public class VeredictosInboundEsquemaTests
{
    private const string Veredictos = "public.\"VeredictosInbound\"";

    private static string Normalizar(string sql) => Regex.Replace(sql, @"\s+", " ");

    private static string Cuerpo
    {
        get
        {
            var sql = AnadeVeredictosInbound.TablaVeredictos;
            var inicio = sql.IndexOf("FUNCTION public.veredicto_inbound_solo_avanza()", StringComparison.Ordinal);
            inicio.Should().BeGreaterThan(-1);
            return Normalizar(sql[inicio..sql.IndexOf("$$;", inicio, StringComparison.Ordinal)]);
        }
    }

    [Fact]
    public void El_veredicto_es_del_Tenant_TCE_con_RLS_forzada_y_una_sola_politica()
    {
        // Mata: quitar ENABLE o FORCE, cambiar la política o añadir otra que deje ver la fila a otro Tenant.
        var normalizado = Normalizar(AnadeVeredictosInbound.TablaVeredictos);

        normalizado.Should().Contain($"ALTER TABLE {Veredictos} ENABLE ROW LEVEL SECURITY;")
            .And.Contain($"ALTER TABLE ONLY {Veredictos} FORCE ROW LEVEL SECURITY;")
            .And.Contain($"CREATE POLICY aislamiento_tenant ON {Veredictos} " +
                         "USING (\"TenantId\" = (SELECT public.app_ctx_tenant_id())) " +
                         "WITH CHECK (\"TenantId\" = (SELECT public.app_ctx_tenant_id()));")
            .And.Contain($"REVOKE ALL ON TABLE {Veredictos} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;")
            .And.Contain($"GRANT SELECT ON TABLE {Veredictos} TO cae_app_soporte;");
        Regex.Matches(normalizado, $@"CREATE POLICY \w+ ON {Regex.Escape(Veredictos)}").Should().ContainSingle();
    }

    [Fact]
    public void Sin_consumidor_el_runtime_solo_lee_y_nadie_escribe_ni_borra()
    {
        // Mata: dar INSERT o UPDATE al runtime antes de que exista el Command con comprobación de cartera que los use (llegan
        // con la PR 2), o dar DELETE. Las pruebas bajo runtime se conceden la escritura en su propia base.
        var normalizado = Normalizar(AnadeVeredictosInbound.TablaVeredictos);

        normalizado.Should().Contain($"GRANT SELECT ON TABLE {Veredictos} TO cae_app_runtime;")
            .And.Contain($"CREATE TRIGGER \"TR_VeredictosInbound_SoloAvanza\" BEFORE INSERT OR UPDATE ON {Veredictos}");
        Regex.Matches(normalizado, @"GRANT [^;]*(INSERT|UPDATE|DELETE|TRUNCATE|ALL)").Should().BeEmpty("la tabla nace sin escritura");
        Regex.Matches(normalizado, @"GRANT [^;]* TO cae_app_aprovisionamiento").Should().BeEmpty();
    }

    [Fact]
    public void El_disparador_no_es_SECURITY_DEFINER_fija_el_search_path_y_no_se_ejecuta_suelto()
    {
        Cuerpo.Should().NotContain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        Normalizar(AnadeVeredictosInbound.TablaVeredictos).Should().Contain(
            "REVOKE ALL ON FUNCTION public.veredicto_inbound_solo_avanza() FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;");
    }

    [Fact]
    public void El_disparador_solo_deja_avanzar_desde_la_ventana_y_el_mismo_usuario_deshace()
    {
        // Mata: dejar nacer un veredicto fuera de la ventana, cambiar una fila que ya no está en ventana, aceptar un usuario
        // que no es el del contexto firmado o comparar con = (un NULL del contexto pasaría en vez de fallar cerrado).
        Cuerpo.Should().Contain("IF NEW.\"Estado\" IS DISTINCT FROM 'EnVentana' THEN RAISE EXCEPTION")
            .And.Contain("IF NEW.\"RegistradoPorUsuarioId\" IS DISTINCT FROM public.app_ctx_usuario_id() THEN RAISE EXCEPTION")
            .And.Contain("IF OLD.\"Estado\" IS DISTINCT FROM 'EnVentana' THEN RAISE EXCEPTION")
            .And.Contain("IF NEW.\"Estado\" = 'Deshecho' THEN IF OLD.\"RegistradoPorUsuarioId\" IS DISTINCT FROM public.app_ctx_usuario_id() THEN RAISE EXCEPTION");
        Cuerpo.Should().NotContain("\"Via\" = 'Manual' AND", "la autoría se comprueba en todas las vías, también en lote");
    }

    [Fact]
    public void La_ventana_se_mide_con_el_reloj_de_la_base_y_no_con_las_horas_que_escribe_la_aplicacion()
    {
        // Mata: fiarse de las horas que manda la aplicación (now() de la transacción o una hora inventada), o mover el límite:
        // Deshacer dura hasta los 10 s incluidos (R-2), y materializar o descartar exige haberlos pasado.
        Cuerpo.Should().Contain("OR NEW.\"RegistradoEnUtc\" < pg_catalog.clock_timestamp() - interval '5 seconds' " +
                "OR NEW.\"RegistradoEnUtc\" > pg_catalog.clock_timestamp() + interval '5 seconds' THEN RAISE EXCEPTION")
            .And.Contain("IF NOT (pg_catalog.clock_timestamp() <= OLD.\"EfectivoDesdeUtc\") THEN RAISE EXCEPTION");
        foreach (var estado in new[] { "Materializado", "Descartado" })
            Cuerpo.Should().Contain($"ELSIF NEW.\"Estado\" = '{estado}' THEN IF NOT (pg_catalog.clock_timestamp() > OLD.\"EfectivoDesdeUtc\") THEN RAISE EXCEPTION");
        foreach (var columna in new[] { "DeshechoEnUtc", "MaterializadoEnUtc", "DescartadoEnUtc" })
            Cuerpo.Should().Contain($"IF NOT (NEW.\"{columna}\" >= pg_catalog.clock_timestamp() - interval '5 seconds' " +
                $"AND NEW.\"{columna}\" <= pg_catalog.clock_timestamp() + interval '5 seconds') THEN RAISE EXCEPTION");
        Cuerpo.Should().NotContain(" now()").And.NotContain("current_timestamp");
    }

    [Fact]
    public void Cada_guarda_del_disparador_lanza_su_propio_error()
    {
        // Mata: que dos guardas compartan error, de modo que una prueba siga en verde porque falla la otra.
        string[] guardas =
        [
            "NaceEnVentana", "HoraRegistro", "Terminal", "Congelado", "PlazoDeshacer", "HoraDeshacer",
            "MaterializarEnVentana", "HoraMaterializar", "DescartarEnVentana", "HoraDescartar",
        ];
        foreach (var guarda in guardas)
            Regex.Matches(Cuerpo, $"CONSTRAINT = 'TR_VeredictosInbound_{guarda}'").Should().ContainSingle(guarda);
        // La autoría es la misma regla al registrar y al deshacer: un solo error, 42501.
        Regex.Matches(Cuerpo, "ERRCODE = '42501', CONSTRAINT = 'TR_VeredictosInbound_Autor'").Should().HaveCount(2);
        Regex.Matches(Cuerpo, "RAISE EXCEPTION").Should().HaveCount(guardas.Length + 2, "ninguna guarda sin su error propio");
    }

    [Fact]
    public void Un_veredicto_solo_se_materializa_con_una_evidencia_de_su_par()
    {
        // Mata: una FK solo a EvidenciaId (otra evidencia del mismo Tenant valdría). Sin índice único por evidencia: revalidar
        // (B-23) es otro veredicto del mismo par sobre la misma evidencia.
        var up = new AnadeVeredictosInbound().UpOperations;
        var tabla = up.OfType<CreateTableOperation>().Single(t => t.Name == "VeredictosInbound");

        tabla.ForeignKeys.Should().ContainSingle(f => f.Name == "FK_VeredictosInbound_EvidenciasInbound_DelMismoPar"
            && f.PrincipalTable == "EvidenciasInbound"
            && f.Columns.SequenceEqual(new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "EvidenciaId" })
            && f.PrincipalColumns!.SequenceEqual(new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "Id" }));
        up.OfType<CreateIndexOperation>().Should().NotContain(i => i.Table == "VeredictosInbound" && i.IsUnique && i.Columns.Contains("EvidenciaId"));
    }

    [Fact]
    public void El_disparador_congela_todas_las_columnas_que_no_son_de_la_transicion()
    {
        // Mata: dejar una columna nueva fuera de la lista de inmutables. La lista sale de la tabla creada, no de memoria.
        var tabla = new AnadeVeredictosInbound().UpOperations.OfType<CreateTableOperation>().Single(t => t.Name == "VeredictosInbound");
        string[] transicion = ["Estado", "DeshechoEnUtc", "MaterializadoEnUtc", "DescartadoEnUtc", "EvidenciaId"];

        foreach (var columna in tabla.Columns.Select(c => c.Name).Except(transicion))
            Cuerpo.Should().Contain($"NEW.\"{columna}\" IS DISTINCT FROM OLD.\"{columna}\"", $"«{columna}» no cambia tras nacer");
    }

    [Fact]
    public void La_tabla_fija_la_ventana_la_coherencia_de_cada_estado_y_un_solo_veredicto_en_ventana()
    {
        // Mata: cambiar la ventana de 10 s, quitar un CHECK o el índice único parcial.
        var up = new AnadeVeredictosInbound().UpOperations;
        var tabla = up.OfType<CreateTableOperation>().Single(t => t.Name == "VeredictosInbound");

        tabla.CheckConstraints.Should().Contain(c => c.Name == "CK_VeredictosInbound_Ventana"
            && c.Sql == "\"EfectivoDesdeUtc\" = \"RegistradoEnUtc\" + interval '10 seconds'");
        tabla.CheckConstraints.Select(c => c.Name).Should().Contain(
            ["CK_VeredictosInbound_Tipo", "CK_VeredictosInbound_Via", "CK_VeredictosInbound_Estado", "CK_VeredictosInbound_Rechazo",
             "CK_VeredictosInbound_EstadoCoherente", "CK_VeredictosInbound_VencimientoNoAnteriorAEmision"]);
        tabla.CheckConstraints.Single(c => c.Name == "CK_VeredictosInbound_EstadoCoherente").Sql
            .Should().Contain("\"DeshechoEnUtc\" >= \"RegistradoEnUtc\" AND \"DeshechoEnUtc\" <= \"EfectivoDesdeUtc\"")
            .And.Contain("\"MaterializadoEnUtc\" > \"EfectivoDesdeUtc\"")
            .And.Contain("\"Estado\" = 'Descartado' AND \"DescartadoEnUtc\" IS NOT NULL AND \"DescartadoEnUtc\" > \"EfectivoDesdeUtc\"");
        // Mata: una causa NULL (el IN quedaría en UNKNOWN, que el CHECK acepta) o un motivo solo de tabuladores.
        tabla.CheckConstraints.Single(c => c.Name == "CK_VeredictosInbound_Rechazo").Sql
            .Should().Contain("\"CausaRechazo\" IS NOT NULL AND \"CausaRechazo\" IN (")
            .And.Contain("\"MotivoRechazo\" IS NOT NULL AND \"MotivoRechazo\" ~ '[^[:space:]\\u0085\\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000]'")
            .And.NotContain("btrim");
        up.OfType<CreateIndexOperation>().Should().ContainSingle(i => i.Name == "IX_VeredictosInbound_UnoEnVentana" && i.IsUnique
            && i.Filter == "\"Estado\" = 'EnVentana'"
            && i.Columns.SequenceEqual(new[] { "TenantId", "ContratoAccesoId", "DocumentoOrigenId" }));
    }

    [Fact]
    public void El_Down_se_niega_primero_si_hay_filas_y_ninguna_SQL_usa_gen_random_uuid_ni_el_GUC_suelto()
    {
        var down = new AnadeVeredictosInbound().DownOperations;
        var guarda = down.First().Should().BeOfType<SqlOperation>().Which;
        guarda.Sql.Should().Be(AnadeVeredictosInbound.NegarDownConDatos);
        guarda.SuppressTransaction.Should().BeFalse();

        var negar = Normalizar(AnadeVeredictosInbound.NegarDownConDatos);
        // Mata: quitar la exigencia de READ COMMITTED (con una instantánea previa al candado, el EXISTS no vería un veredicto
        // confirmado entre medias y el DROP lo borraría).
        var aislamiento = negar.IndexOf(
            "IF pg_catalog.current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION", StringComparison.Ordinal);
        aislamiento.Should().BeGreaterThan(-1);
        negar.Should().Contain("USING ERRCODE = '25000'");
        var bloqueo = negar.IndexOf($"LOCK TABLE {Veredictos} IN ACCESS EXCLUSIVE MODE;", StringComparison.Ordinal);
        var sinForce = negar.IndexOf($"ALTER TABLE ONLY {Veredictos} NO FORCE ROW LEVEL SECURITY;", StringComparison.Ordinal);
        var rlsActiva = negar.IndexOf(
            "IF pg_catalog.row_security_active('public.\"VeredictosInbound\"'::regclass) THEN RAISE EXCEPTION", StringComparison.Ordinal);
        var cuenta = negar.IndexOf($"IF EXISTS (SELECT 1 FROM {Veredictos}) THEN", StringComparison.Ordinal);
        bloqueo.Should().BeGreaterThan(aislamiento);
        sinForce.Should().BeGreaterThan(bloqueo);
        rlsActiva.Should().BeGreaterThan(sinForce);
        cuenta.Should().BeGreaterThan(rlsActiva);
        negar.Should().NotContain("DISABLE ROW LEVEL SECURITY");

        var todo = AnadeVeredictosInbound.TablaVeredictos + AnadeVeredictosInbound.NegarDownConDatos + AnadeVeredictosInbound.QuitaDisparador;
        todo.Replace("pg_catalog.current_setting('transaction_isolation')", string.Empty, StringComparison.Ordinal)
            .Should().NotContain("gen_random_uuid").And.NotContain("current_setting(");
    }
}
