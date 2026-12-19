using System.Text.RegularExpressions;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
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

    /// <summary>
    /// Columnas de la entidad en el modelo vivo de EF (no en el CreateTableOperation): una columna que se añada más tarde con
    /// otra migración también tiene que pasar por estas pruebas. Mismo patrón que <c>ColumnasSensiblesDeSoporteClasificadasTests</c>.
    /// </summary>
    private static IReadOnlyList<string> ColumnasDelModelo()
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;
        using var contexto = new CaeManagerDbContext(
            opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        var entidad = contexto.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(PendienteValidacionInbound))!;
        var tabla = StoreObjectIdentifier.Table(entidad.GetTableName()!, entidad.GetSchema());
        return entidad.GetProperties().Select(p => p.GetColumnName(tabla)!).ToList();
    }

    private static string CuerpoDisparador
    {
        get
        {
            var sql = new SubidaOriginalPendienteInbound().UpOperations.OfType<SqlOperation>().Single().Sql;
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
        // Mata: dar DELETE, ampliar el UPDATE más allá de Estado, ResueltoEnUtc y TipoDocumentoId o dar algo a aprovisionamiento.
        var normalizado = Normalizar(AnadeIndicePendientesValidacionInbound.TablaPendientes);

        normalizado.Should().Contain($"GRANT SELECT, INSERT ON TABLE {Pendientes} TO cae_app_runtime;")
            .And.Contain($"GRANT UPDATE (\"Estado\", \"ResueltoEnUtc\", \"TipoDocumentoId\") ON TABLE {Pendientes} TO cae_app_runtime;")
            .And.Contain($"CREATE TRIGGER \"TR_PendientesValidacionInbound_SoloAvanza\" BEFORE INSERT OR UPDATE ON {Pendientes}");
        Regex.Matches(normalizado, @"GRANT [^;]*(DELETE|TRUNCATE|ALL)").Should().BeEmpty("el índice no se borra: se resuelve");
        Regex.Matches(normalizado, @"GRANT [^;]* TO cae_app_aprovisionamiento").Should().BeEmpty();
        Regex.Matches(normalizado, @"GRANT ").Should().HaveCount(3);
        normalizado.Should().NotContain("SECURITY DEFINER").And.NotContain("GRANT EXECUTE");
    }

    [Fact]
    public void El_disparador_no_es_SECURITY_DEFINER_fija_el_search_path_y_protege_toda_columna_que_no_sea_la_salida()
    {
        // Mata: quitar del disparador la comparación de una columna, añadir una columna a la entidad (en esta u otra migración)
        // sin protegerla, o dejar que el tipo cambie en una entrada ya resuelta.
        var cuerpo = Normalizar(CuerpoDisparador);

        cuerpo.Should().NotContain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'")
            .And.Contain("IF NEW.\"Estado\" IS DISTINCT FROM 'PendienteDeVeredicto' OR NEW.\"ResueltoEnUtc\" IS NOT NULL THEN")
            .And.Contain("IF OLD.\"Estado\" IS DISTINCT FROM 'PendienteDeVeredicto' THEN");
        cuerpo.Should().NotContain("NEW.\"TipoDocumentoId\" IS DISTINCT FROM OLD.\"TipoDocumentoId\"",
            "el tipo se corresponde mientras la entrada está pendiente; una resuelta ya no admite ningún UPDATE");
        foreach (var columna in ColumnasDelModelo().Except(["Estado", "ResueltoEnUtc", "TipoDocumentoId"]))
            cuerpo.Should().Contain($"NEW.\"{columna}\" IS DISTINCT FROM OLD.\"{columna}\"", columna);
    }

    [Fact]
    public void El_indice_solo_guarda_ids_instantes_y_estado()
    {
        // Mata: añadir una columna de archivo, de texto libre, de nombre, de fecha del Documento o un Tenant de origen copiado
        // (D-4: solo metadatos; el Tenant TEC sale del contrato), aquí o en una migración posterior.
        var tabla = Tabla;
        string[] esperadas =
            ["Id", "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "TrabajadorOrigenId",
             "TipoDocumentoId", "IndexadoEnUtc", "Estado", "ResueltoEnUtc"];

        tabla.Columns.Select(c => c.Name).Should().BeEquivalentTo(esperadas);
        var subida = new SubidaOriginalPendienteInbound().UpOperations.OfType<AddColumnOperation>().Single();
        subida.Name.Should().Be("SubidoEnUtc");
        subida.ClrType.Should().Be(typeof(DateTime));
        subida.IsNullable.Should().BeTrue();
        ColumnasDelModelo().Should().BeEquivalentTo(esperadas.Append(subida.Name));
        tabla.Columns.Where(c => c.ClrType == typeof(string)).Should().ContainSingle()
            .Which.Name.Should().Be("Estado");
        tabla.CheckConstraints.Should().Contain(c => c.Name == "CK_PendientesValidacionInbound_Estado"
            && c.Sql == "\"Estado\" IN ('PendienteDeVeredicto', 'ConVeredicto', 'Retirado')");
        tabla.ForeignKeys.Should().HaveCount(2).And.OnlyContain(f => f.Columns[0] == "TenantId" && f.PrincipalColumns![0] == "TenantId",
            "el contrato y el tipo son siempre del propio Tenant TCE");
    }

    [Fact]
    public void La_unicidad_y_las_dos_lecturas_tienen_su_indice_filtrado_a_las_pendientes()
    {
        // Mata: quitar la unicidad que hace idempotente al escritor, cambiar columnas o filtro de los índices de lectura, o
        // quitar el índice sin filtro que sirve a la FK del contrato.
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
        indices.Should().ContainSingle(i => i.Name == "IX_PendientesValidacionInbound_TenantId_ContratoAccesoId" && !i.IsUnique
            && i.Filter == null
            && i.Columns.SequenceEqual(new[] { "TenantId", "ContratoAccesoId" }));
    }

    [Fact]
    public void El_Down_se_niega_primero_si_hay_filas_y_ninguna_SQL_usa_gen_random_uuid_ni_el_GUC_suelto()
    {
        // Mata: un Down que borre entradas sin avisar (el reclamo volvería a pedir lo ya subido, IN-D7), o un id que no sea v7.
        var down = new AnadeIndicePendientesValidacionInbound().DownOperations;
        var guarda = down.First().Should().BeOfType<SqlOperation>().Which;
        guarda.Sql.Should().Be(AnadeIndicePendientesValidacionInbound.NegarDownConDatos);
        // Mata: sacar la guarda de la transacción de la migración (suppressTransaction): si abortara, el NO FORCE quedaría
        // aplicado.
        guarda.SuppressTransaction.Should().BeFalse();
        AnadeIndicePendientesValidacionInbound.NegarDownConDatos.Should()
            .Contain($"LOCK TABLE {Pendientes} IN ACCESS EXCLUSIVE MODE;")
            .And.Contain($"IF EXISTS (SELECT 1 FROM {Pendientes}) THEN");

        // Mata: contar las entradas con FORCE puesto (sin Tenant en el contexto, el propietario no vería ninguna y el Down
        // borraría las de todos), quitar FORCE después de contar, o quitar la negativa cuando la RLS sigue activa.
        var negar = Normalizar(AnadeIndicePendientesValidacionInbound.NegarDownConDatos);
        var sinForce = negar.IndexOf($"ALTER TABLE ONLY {Pendientes} NO FORCE ROW LEVEL SECURITY;", StringComparison.Ordinal);
        var rlsActiva = negar.IndexOf(
            "IF pg_catalog.row_security_active('public.\"PendientesValidacionInbound\"'::regclass) THEN RAISE EXCEPTION",
            StringComparison.Ordinal);
        var cuenta = negar.IndexOf($"IF EXISTS (SELECT 1 FROM {Pendientes}) THEN", StringComparison.Ordinal);
        sinForce.Should().BeGreaterThan(-1);
        rlsActiva.Should().BeGreaterThan(sinForce);
        cuenta.Should().BeGreaterThan(rlsActiva);
        negar.Should().NotContain("DISABLE ROW LEVEL SECURITY", "basta con quitar FORCE: el propietario deja de estar sujeto")
            .And.NotContain("SECURITY DEFINER");

        var todo = AnadeIndicePendientesValidacionInbound.TablaPendientes + AnadeIndicePendientesValidacionInbound.QuitaDisparador;
        todo.Should().NotContain("gen_random_uuid").And.NotContain("current_setting(");
        AnadeIndicePendientesValidacionInbound.QuitaDisparador.Should()
            .Contain("DROP FUNCTION public.pendiente_validacion_inbound_solo_avanza();");
    }
}
