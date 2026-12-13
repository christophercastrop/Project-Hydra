using System.Text.Json;
using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Configuracion;

public partial class ConfiguracionInboundTenantBajoRuntimeTests
{
    private static readonly DateOnly Dia = new(2026, 12, 14);

    private async Task<(Guid Primero, Guid Segundo)> CrearCentrosAsync(Guid tenantId)
    {
        await using var contexto = Contexto(tenantId);
        var empresa = Empresa.CrearComoCliente("Cliente empresarial de prueba", "B10380186", false, null, null);
        var primero = new Centro(empresa.Id, empresa.Id, "Nave norte");
        var segundo = new Centro(empresa.Id, empresa.Id, "Nave sur");
        contexto.AddRange(empresa, primero, segundo);
        await contexto.SaveChangesAsync();
        return (primero.Id, segundo.Id);
    }

    [Fact]
    public void Los_CHECK_del_modelo_y_la_migracion_coinciden_con_saltos_LF()
    {
        using var contexto = Contexto(_tceX.Id);
        var modelo = contexto.GetService<IDesignTimeModel>().Model;
        var cambios = new AnadeEntregasAvisosInternosInbound().UpOperations;
        var tablas = new AnadeAvisosProgramadosInbound().UpOperations.Concat(cambios).OfType<CreateTableOperation>().ToList();
        var esperados = tablas.SelectMany(t => t.CheckConstraints.Select(c => (Tabla: t.Name, c.Name, c.Sql))).ToList();
        foreach (var cambio in cambios.OfType<AddCheckConstraintOperation>())
        {
            esperados.RemoveAll(c => c.Tabla == cambio.Table && c.Name == cambio.Name);
            esperados.Add((cambio.Table, cambio.Name, cambio.Sql));
        }
        esperados.Should().HaveCount(7);
        var nombres = tablas.Select(t => t.Name).ToHashSet();
        var actuales = modelo.GetEntityTypes().Where(t => nombres.Contains(t.GetTableName()!))
            .SelectMany(t => t.GetCheckConstraints().Select(c => (Tabla: t.GetTableName(), c.Name, c.Sql))).ToList();
        actuales.Should().BeEquivalentTo(esperados);
        actuales.Should().OnlyContain(c => !c.Sql.Contains('\r'));
    }

    [Fact]
    public void El_alta_del_vinculo_y_la_ventana_de_reserva_usan_el_reloj_de_la_sentencia()
    {
        var operaciones = new AnadeAvisosProgramadosInbound().UpOperations.OfType<SqlOperation>();
        var sql = Regex.Replace(string.Join("\n", operaciones.Select(o => o.Sql)), @"\s+", " ");
        sql.Should().Contain("NEW.\"CreadoEl\" := (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date;")
            .And.Contain("AND NEW.\"ReservadoEnUtc\" > statement_timestamp() - interval '5 minutes' " +
                         "AND NEW.\"ReservadoEnUtc\" < statement_timestamp() + interval '5 minutes')")
            .And.Contain("NEW.\"Estado\" = 'Pendiente' AND OLD.\"ReservadoEnUtc\" <= statement_timestamp() - interval '3 hours'");
    }

    private static async Task<(ReglaAvisoTenantInbound Regla, GrupoDestinoAvisoInbound Grupo)> PrepararAsync(
        CaeManagerDbContext contexto, bool resumen = false)
    {
        var regla = resumen
            ? ReglaAvisoTenantInbound.DeSerieIniciales(Dia).Single(r => r.DiaResumen != null)
            : ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Dia, todosLosCentros: true);
        var grupo = new GrupoDestinoAvisoInbound();
        var repositorio = new AvisosInboundRepository(contexto);
        repositorio.Agregar(regla);
        repositorio.Agregar(grupo);
        await contexto.SaveChangesAsync();
        return (regla, grupo);
    }

    [Fact]
    public async Task La_RLS_forzada_aisla_reglas_grupos_y_avisos_incluso_sin_filtros_de_EF_y_sin_firma()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, grupo) = await PrepararAsync(x);
        var (centro, segundo) = await CrearCentrosAsync(_tceX.Id);
        regla.EditarCentrosVisibles(false, [centro], new HashSet<Guid> { centro, segundo }, Dia, visibilidadCompleta: true);
        await x.SaveChangesAsync();
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        x.Add(aviso);
        await x.SaveChangesAsync();

        await using var y = Contexto(_tceY.Id, _usuarioY);
        var (otra, destino) = await PrepararAsync(y);
        (await y.ReglasAvisoCentrosInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await x.ReglasAvisoCentrosInbound.SingleAsync()).CentroId.Should().Be(centro);
        y.Add(AvisoProgramadoInbound.Programar(destino.Id, otra, aviso.HechoId, Dia));
        await y.SaveChangesAsync();
        (await y.ReglasAvisoInbound.IgnoreQueryFilters().Select(r => r.Id).ToListAsync()).Should().Equal(otra.Id);
        (await y.GruposDestinoAvisoInbound.IgnoreQueryFilters().Select(g => g.Id).ToListAsync()).Should().Equal(destino.Id);
        (await y.AvisosProgramados.IgnoreQueryFilters().Select(a => a.ReglaId).ToListAsync()).Should().Equal(otra.Id);
        (await x.AvisosProgramados.IgnoreQueryFilters().Select(a => a.Id).ToListAsync()).Should().Equal(aviso.Id);
        (await y.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "Estado" = 'EnCurso', "Intentos" = 1, "ReservadoEnUtc" = now() WHERE "Id" = {aviso.Id}
            """)).Should().Be(0);
        var cruce = await Assert.ThrowsAsync<PostgresException>(() => y.Database.ExecuteSqlAsync($"""
            INSERT INTO "GruposDestinoAvisoInbound" ("Id", "TenantId", "Destino")
            VALUES ({IdentificadorEntidad.Nuevo()}, {_tceX.Id}, 'GestoresCaeInternos')
            """));
        cruce.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena)).Options;
        await using var sinFirma = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = _tceX.Id });
        (await sinFirma.ReglasAvisoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await sinFirma.ReglasAvisoCentrosInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await sinFirma.GruposDestinoAvisoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await sinFirma.AvisosProgramados.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        foreach (var tabla in new[] { "ReglasAvisoInbound", "ReglasAvisoCentrosInbound", "GruposDestinoAvisoInbound", "AvisosProgramados" })
        {
            var vinculo = tabla == "ReglasAvisoCentrosInbound";
            (await sinFirma.Database.SqlQuery<bool>($"""
                SELECT current_user = 'cae_app_runtime' AND relrowsecurity AND relforcerowsecurity
                    AND pg_catalog.row_security_active(oid) AND has_table_privilege(oid, 'SELECT')
                    AND has_table_privilege(oid, 'INSERT') AND NOT has_column_privilege(oid, 'TenantId', 'UPDATE')
                    AND NOT has_column_privilege(oid, 'Id', 'UPDATE') AND NOT has_any_column_privilege(oid, 'REFERENCES')
                    AND NOT has_table_privilege(oid, 'TRUNCATE, TRIGGER, MAINTAIN')
                    AND has_table_privilege(oid, 'DELETE') = {vinculo}
                    AND (NOT {vinculo} OR NOT has_any_column_privilege(oid, 'UPDATE')) AS "Value"
                FROM pg_catalog.pg_class WHERE relnamespace = 'public'::regnamespace AND relname = {tabla}
                """).SingleAsync()).Should().BeTrue(tabla);
            foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
            {
                (await x.Database.SqlQuery<bool>($"""
                    SELECT has_any_column_privilege({rol}::name, oid, 'SELECT, INSERT, UPDATE, REFERENCES')
                        OR has_table_privilege({rol}::name, oid, 'DELETE, TRUNCATE, TRIGGER, MAINTAIN') AS "Value"
                    FROM pg_catalog.pg_class WHERE relnamespace = 'public'::regnamespace AND relname = {tabla}
                    """).SingleAsync()).Should().BeFalse(rol);
            }
        }
    }

    [Theory]
    [InlineData(true, "FK_AvisosProgramados_Regla")]
    [InlineData(false, "FK_AvisosProgramados_Grupo")]
    public async Task Un_aviso_no_admite_la_regla_ni_el_grupo_de_otro_Tenant(bool cruzarRegla, string restriccion)
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        await using var y = Contexto(_tceY.Id, _usuarioY);
        var (reglaX, grupoX) = await PrepararAsync(x);
        var (reglaY, grupoY) = await PrepararAsync(y);
        x.Add(AvisoProgramadoInbound.Programar(cruzarRegla ? grupoX.Id : grupoY.Id,
            cruzarRegla ? reglaY : reglaX, Guid.NewGuid(), Dia));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => x.SaveChangesAsync());
        var pg = Assert.IsType<PostgresException>(error.InnerException);
        pg.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        pg.ConstraintName.Should().Be(restriccion);
    }

    [Fact]
    public async Task Sistema_no_puede_dar_de_alta_una_regla_propia_aun_con_el_Tenant_firmado()
    {
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var contexto = Contexto(_tceX.Id, sistema: true);
        (await contexto.Database.SqlQuery<bool>($"""
            SELECT public.app_ctx_tenant_id() = {_tceX.Id} AND public.app_ctx_usuario_id() IS NULL AS "Value"
            """).SingleAsync()).Should().BeTrue();
        contexto.Add(ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Dia, todosLosCentros: true));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => contexto.SaveChangesAsync());
        Assert.IsType<PostgresException>(error.InnerException).SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Sistema_puede_crear_la_serie_pero_no_modificarla_ni_borrarla()
    {
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        var hoy = DiaDeNegocio.De(DateTime.UtcNow);
        await using var contexto = Contexto(_tceX.Id, sistema: true);
        var regla = ReglaAvisoTenantInbound.DeSerieIniciales(hoy).First();
        contexto.Add(regla);
        await contexto.SaveChangesAsync();
        var cambio = await Assert.ThrowsAsync<PostgresException>(() => contexto.ReglasAvisoInbound
            .Where(r => r.Id == regla.Id).ExecuteUpdateAsync(c => c.SetProperty(r => r.Revision, 2)));
        cambio.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        var baja = await Assert.ThrowsAsync<PostgresException>(() => contexto.ReglasAvisoInbound
            .Where(r => r.Id == regla.Id).ExecuteDeleteAsync());
        baja.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Theory]
    [InlineData("SinCambios")]
    [InlineData("ActivaDesde")]
    [InlineData("Asunto")]
    [InlineData("Cuerpo")]
    [InlineData("TodosLosCentros")]
    [InlineData("PorCorreo")]
    [InlineData("AlIniciarSesion")]
    [InlineData("Activa")]
    [InlineData("Revision")]
    [InlineData("RevisionProgramacion")]
    [InlineData("RepetirCadaDias")]
    [InlineData("DiasUmbral")]
    [InlineData("TenantId")]
    [InlineData("SinUsuarioNiAmbito")]
    public async Task El_alta_sin_usuario_exige_la_serie_intacta_y_el_ambito_del_Tenant_propietario(string cambio)
    {
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = cambio == "SinUsuarioNiAmbito" ? null : AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var contexto = Contexto(_tceX.Id, sistema: true);
        var hoy = DiaDeNegocio.De(DateTime.UtcNow);
        var regla = ReglaAvisoTenantInbound.DeSerieIniciales(hoy).Single(r => r.DiasUmbral == 30);

        // El INSERT directo evita que el interceptor de sellado sustituya el TenantId ajeno.
        Task<int> InsertarAsync() => contexto.Database.ExecuteSqlAsync($"""
            INSERT INTO "ReglasAvisoInbound" ("Id", "TenantId", "Nombre", "DeSerie", "Activa", "ActivaDesde",
                "Disparador", "DiasUmbral", "RepetirCadaDias", "Estados", "DiaResumen", "TodosLosCentros",
                "PorCorreo", "AlIniciarSesion", "Asunto", "Cuerpo", "Retirada", "RevisionProgramacion", "Revision")
            VALUES ({regla.Id}, {(cambio == "TenantId" ? _tceY.Id : _tceX.Id)}, {regla.Nombre}, true, {cambio != "Activa"},
                (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date - {(cambio == "ActivaDesde" ? 1 : 0)},
                'Vencimiento', {(cambio == "DiasUmbral" ? 15 : regla.DiasUmbral)},
                {(cambio == "RepetirCadaDias" ? 1 : 0)}, ARRAY[]::integer[], NULL,
                {cambio != "TodosLosCentros"}, {cambio != "PorCorreo"}, {cambio != "AlIniciarSesion"},
                {(cambio == "Asunto" ? "Otro" : regla.Asunto)}, {(cambio == "Cuerpo" ? "Otro" : regla.Cuerpo)},
                false, {(cambio == "RevisionProgramacion" ? 2 : 1)}, {(cambio == "Revision" ? 2 : 1)})
            """);

        if (cambio == "SinCambios")
        {
            (await InsertarAsync()).Should().Be(1);
            (await contexto.ReglasAvisoInbound.AnyAsync(r => r.Id == regla.Id)).Should().BeTrue();
            return;
        }

        var alta = await Assert.ThrowsAsync<PostgresException>(InsertarAsync);
        alta.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        alta.MessageText.Should().Be(cambio == "TenantId"
            ? "Se requiere el contexto firmado del Tenant TCE."
            : "Sin usuario solo se admite el alta inicial de serie por Sistema.");
    }

    [Fact]
    public async Task Sistema_puede_leer_los_Centros_de_la_regla_pero_no_cambiar_la_seleccion()
    {
        var (primero, segundo) = await CrearCentrosAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Dia,
            todosLosCentros: false, [primero], new HashSet<Guid> { primero });
        x.Add(regla);
        await x.SaveChangesAsync();

        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var contexto = Contexto(_tceX.Id, sistema: true);
        (await contexto.ReglasAvisoCentrosInbound.SingleAsync()).CentroId.Should().Be(primero);
        (await contexto.Database.ExecuteSqlAsync($"""
            DELETE FROM "ReglasAvisoCentrosInbound" WHERE "ReglaId" = {regla.Id}
            """)).Should().Be(0);
        var alta = await Assert.ThrowsAsync<PostgresException>(() => contexto.Database.ExecuteSqlAsync($"""
            INSERT INTO "ReglasAvisoCentrosInbound" ("Id", "TenantId", "ReglaId", "CentroId")
            VALUES ({IdentificadorEntidad.Nuevo()}, {_tceX.Id}, {regla.Id}, {segundo})
            """));
        alta.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task La_base_rechaza_repetir_revision_retroceder_la_vigencia_y_reactivar_tras_retirar()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, _) = await PrepararAsync(x);
        await RechazarAsync($"""
            UPDATE "ReglasAvisoInbound" SET "Activa" = false, "Revision" = "Revision" WHERE "Id" = {regla.Id}
            """);
        await RechazarAsync($"""
            UPDATE "ReglasAvisoInbound" SET "TodosLosCentros" = false WHERE "Id" = {regla.Id}
            """);
        await RechazarAsync($"""
            UPDATE "ReglasAvisoInbound" SET "ActivaDesde" = "ActivaDesde" - 1, "Revision" = 2 WHERE "Id" = {regla.Id}
            """);
        regla.Retirar();
        await x.SaveChangesAsync();
        await RechazarAsync($"""
            UPDATE "ReglasAvisoInbound" SET "Retirada" = false, "Activa" = true, "Revision" = 3 WHERE "Id" = {regla.Id}
            """);

        async Task RechazarAsync(FormattableString orden)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync(orden));
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            error.ConstraintName.Should().Be("TR_ReglasAvisoInbound_Cambio");
        }
    }

    [Fact]
    public async Task La_regla_guarda_el_mensaje_y_un_cambio_solo_de_Centros_conserva_los_no_visibles_y_exige_revision()
    {
        var (visible, oculto) = await CrearCentrosAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, _) = await PrepararAsync(x);
        regla.EditarMensaje(false, true, "Asunto editado", "Texto del aviso");
        regla.EditarCentrosVisibles(false, [visible, oculto], new HashSet<Guid> { visible, oculto }, Dia, visibilidadCompleta: true);
        await x.SaveChangesAsync();
        await using var otro = Contexto(_tceX.Id, _usuarioX);
        var actual = (await new AvisosInboundRepository(otro).ObtenerReglaAsync(regla.Id))!;
        actual.PorCorreo.Should().BeFalse();
        actual.AlIniciarSesion.Should().BeTrue();
        actual.Asunto.Should().Be("Asunto editado");
        actual.Cuerpo.Should().Be("Texto del aviso");
        var visibles = new HashSet<Guid> { visible };
        actual.ContarCentrosNoVisibles(visibles).Should().Be(1);
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var repositorio = new AvisosInboundRepository(lectura);
        (await repositorio.ObtenerReglaAsync(regla.Id))!.Centros.Should().HaveCount(2);
        Assert.Throws<InvalidOperationException>(() => actual.EditarCentrosVisibles(true, [], visibles, Dia, visibilidadCompleta: false));
        actual.EditarCentrosVisibles(false, [], visibles, Dia, visibilidadCompleta: false);
        await otro.SaveChangesAsync();
        var guardada = (await repositorio.ObtenerReglaAsync(regla.Id))!;
        guardada.Revision.Should().Be(regla.Revision + 1);
        guardada.Centros.Single().CentroId.Should().Be(oculto);
        guardada.TodosLosCentros.Should().BeFalse();
        var todos = new HashSet<Guid> { visible, oculto };
        Assert.Throws<ArgumentException>(() => guardada.EditarCentrosVisibles(false, [], todos, Dia, visibilidadCompleta: true));
        guardada.EditarCentrosVisibles(true, [], todos, Dia, visibilidadCompleta: true);
        await lectura.SaveChangesAsync();
        var completa = (await new AvisosInboundRepository(otro).ObtenerReglaAsync(regla.Id))!;
        completa.TodosLosCentros.Should().BeTrue();
        completa.Centros.Should().BeEmpty();
        regla.EditarMensaje(true, true, "Obsoleto", "Texto");
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => x.SaveChangesAsync());
    }

    [Fact]
    public async Task Una_seleccion_sin_cargar_o_sin_vinculos_no_se_convierte_en_todos_los_Centros()
    {
        var (primero, segundo) = await CrearCentrosAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, _) = await PrepararAsync(x);
        var antes = await DiaEnMadridAsync();
        regla.EditarCentrosVisibles(false, [primero], new HashSet<Guid> { primero, segundo }, Dia.AddYears(-10), visibilidadCompleta: true);
        await x.SaveChangesAsync();
        var alta = regla.Centros.Single().CreadoEl;
        alta.Should().BeOneOf(antes, await DiaEnMadridAsync());
        (await x.ReglasAvisoCentrosInbound.AsNoTracking().SingleAsync()).CreadoEl.Should().Be(alta);

        var sinCargar = await x.ReglasAvisoInbound.AsNoTracking().SingleAsync();
        sinCargar.Centros.Should().BeEmpty();
        sinCargar.ParaMotor().AplicaEl(primero, DateOnly.MaxValue).Should().BeFalse();
        var ampliar = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            UPDATE "ReglasAvisoInbound" SET "TodosLosCentros" = true, "Revision" = "Revision" + 1 WHERE "Id" = {regla.Id}
            """));
        ampliar.ConstraintName.Should().Be("TR_ReglasAvisoInbound_TodosLosCentros");
        var altaDirecta = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            INSERT INTO "ReglasAvisoCentrosInbound" ("Id", "TenantId", "ReglaId", "CentroId")
            VALUES ({IdentificadorEntidad.Nuevo()}, {_tceX.Id}, {regla.Id}, {segundo})
            """));
        altaDirecta.ConstraintName.Should().Be("TR_ReglasAvisoCentrosInbound_Alta");
        (await x.Database.ExecuteSqlAsync($"""
            DELETE FROM "ReglasAvisoCentrosInbound" WHERE "ReglaId" = {regla.Id}
            """)).Should().Be(1);

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var vacia = (await new AvisosInboundRepository(lectura).ObtenerReglaAsync(regla.Id))!;
        vacia.Centros.Should().BeEmpty();
        vacia.ParaMotor().TodosLosCentros.Should().BeFalse();
        vacia.ParaMotor().AplicaEl(segundo, DateOnly.MaxValue).Should().BeFalse();
        vacia.EditarCentrosVisibles(true, [], new HashSet<Guid> { primero, segundo }, Dia, visibilidadCompleta: true);
        await lectura.SaveChangesAsync();
        (await x.ReglasAvisoInbound.AsNoTracking().SingleAsync()).TodosLosCentros.Should().BeTrue();

        Task<DateOnly> DiaEnMadridAsync() => x.Database.SqlQueryRaw<DateOnly>("""
            SELECT (statement_timestamp() AT TIME ZONE 'Europe/Madrid')::date AS "Value"
            """).SingleAsync();
    }

    [Fact]
    public async Task Vaciar_el_contexto_tras_pasar_a_todos_los_Centros_con_vinculos_impide_el_COMMIT()
    {
        var (centro, _) = await CrearCentrosAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Dia,
            todosLosCentros: false, [centro], new HashSet<Guid> { centro });
        x.Add(regla);
        await x.SaveChangesAsync();

        await using var transaccion = await x.Database.BeginTransactionAsync();
        (await x.Database.ExecuteSqlAsync($"""
            UPDATE "ReglasAvisoInbound" SET "TodosLosCentros" = true, "Revision" = "Revision" + 1 WHERE "Id" = {regla.Id}
            """)).Should().Be(1);
        await x.Database.ExecuteSqlRawAsync("SELECT set_config('app.contexto', '', true)");
        var error = await Assert.ThrowsAsync<PostgresException>(() => transaccion.CommitAsync());
        error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task La_base_rechaza_el_alta_de_un_Centro_incluso_en_la_misma_revision_que_retira_la_regla()
    {
        var (centro, _) = await CrearCentrosAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, _) = await PrepararAsync(x);
        await using var transaccion = await x.Database.BeginTransactionAsync();
        await x.Database.ExecuteSqlAsync($"""
            UPDATE "ReglasAvisoInbound" SET "Retirada" = true, "Activa" = false, "TodosLosCentros" = false,
                "Revision" = "Revision" + 1 WHERE "Id" = {regla.Id}
            """);
        await x.Database.ExecuteSqlAsync($"""
            INSERT INTO "ReglasAvisoCentrosInbound" ("Id", "TenantId", "ReglaId", "CentroId")
            VALUES ({IdentificadorEntidad.Nuevo()}, {_tceX.Id}, {regla.Id}, {centro})
            """);
        var alta = await Assert.ThrowsAsync<PostgresException>(() => transaccion.CommitAsync());
        alta.ConstraintName.Should().Be("TR_ReglasAvisoCentrosInbound_Alta");
    }

    [Fact]
    public async Task El_CHECK_del_nombre_y_del_mensaje_rechaza_excesos_controles_y_textos_en_blanco()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, _) = await PrepararAsync(x);
        var asunto = new string('a', 199) + "\U0001F4E7";
        var cuerpo = new string('b', 3997) + "\r\n\t";
        regla.Editar(asunto, regla.ParaMotor().Pauta, Dia);
        regla.EditarMensaje(true, false, asunto, cuerpo);
        await x.SaveChangesAsync();
        var guardada = await x.ReglasAvisoInbound.AsNoTracking().SingleAsync();
        guardada.Nombre.Should().Be(asunto);
        guardada.Asunto.Should().Be(asunto);
        guardada.Cuerpo.Should().Be(cuerpo);
        foreach (var invalido in new[] { asunto + " ", "a\tb", "a\nb", "a\rb", "a\u0085b", " \t ", "\u00A0" })
        {
            await RechazarAsync(invalido, asunto, cuerpo);
            await RechazarAsync(asunto, invalido, cuerpo);
        }
        foreach (var invalido in new[] { cuerpo + " ", "a\vb", "a\u007fb", "a\u0085b", " \t\r\n " })
            await RechazarAsync(asunto, asunto, invalido);

        async Task RechazarAsync(string nombre, string titulo, string texto)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
                UPDATE "ReglasAvisoInbound" SET "Nombre" = {nombre}, "Asunto" = {titulo}, "Cuerpo" = {texto},
                    "Revision" = "Revision" + 1 WHERE "Id" = {regla.Id}
                """));
            error.ConstraintName.Should().Be("CK_ReglasAvisoInbound_Configuracion");
        }
    }

    [Theory]
    [InlineData(true, "FK_ReglasAvisoCentrosInbound_Regla")]
    [InlineData(false, "FK_ReglasAvisoCentrosInbound_Centro")]
    public async Task El_vinculo_no_admite_una_regla_ni_un_Centro_de_otro_Tenant(bool cruzarRegla, string restriccion)
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        await using var y = Contexto(_tceY.Id, _usuarioY);
        var (regla, _) = await PrepararAsync(cruzarRegla ? y : x);
        var (centro, _) = await CrearCentrosAsync(cruzarRegla ? _tceX.Id : _tceY.Id);
        var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            INSERT INTO "ReglasAvisoCentrosInbound" ("Id", "TenantId", "ReglaId", "CentroId")
            VALUES ({IdentificadorEntidad.Nuevo()}, {_tceX.Id}, {regla.Id}, {centro})
            """));
        error.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        error.ConstraintName.Should().Be(restriccion);
    }

    [Fact]
    public async Task Las_pautas_se_reconstruyen_y_una_edicion_obsoleta_no_revierte_la_pausa()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var reglas = ReglaAvisoTenantInbound.DeSerieIniciales(Dia);
        x.ReglasAvisoInbound.AddRange(reglas);
        var propia = ReglaAvisoTenantInbound.Propia("Estados", PautaAvisoInbound.PorEstado(2,
            EstadoParaAvisoInbound.EnTolerancia, EstadoParaAvisoInbound.PendienteDeSubir), Dia, todosLosCentros: true);
        x.Add(propia);
        await x.SaveChangesAsync();
        await using var concurrente = Contexto(_tceX.Id, _usuarioX);
        var leidas = await concurrente.ReglasAvisoInbound.ToListAsync();
        foreach (var original in reglas.Append(propia))
        {
            var leida = leidas.Single(r => r.Id == original.Id);
            leida.ParaMotor().Should().BeEquivalentTo(original.ParaMotor());
        }

        var ola = reglas.Single(r => r.DiasUmbral == 30);
        ola.Editar(ola.Nombre, PautaAvisoInbound.Vencimiento(10, 3), Dia.AddDays(1));
        ola.CambiarEstado(false, Dia.AddDays(1));
        await x.SaveChangesAsync();
        leidas.Single(r => r.Id == ola.Id).Editar(ola.Nombre, PautaAvisoInbound.Vencimiento(12), Dia);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => concurrente.SaveChangesAsync());
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var guardada = (await new AvisosInboundRepository(lectura).ObtenerReglaAsync(ola.Id))!;
        guardada.Activa.Should().BeFalse();
        guardada.ActivaDesde.Should().Be(Dia.AddDays(1));
        guardada.ParaMotor().Pauta.DiasUmbral.Should().Be(10);
        guardada.CambiarEstado(true, Dia.AddDays(3));
        await lectura.SaveChangesAsync();
        (await new AvisosInboundRepository(x).ObtenerReglaAsync(ola.Id))!.ActivaDesde.Should().Be(Dia.AddDays(3));
    }

    [Fact]
    public async Task La_base_impide_disfrazar_retirar_o_borrar_una_regla_de_serie_y_rechaza_pautas_invalidas()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var regla = ReglaAvisoTenantInbound.DeSerieIniciales(Dia).Single(r => r.DiasUmbral == 30);
        x.Add(regla);
        await x.SaveChangesAsync();
        foreach (var cambio in new[]
                 {
                     "\"Nombre\" = 'Vencimiento a 7 días'", "\"Disparador\" = 'DocumentoNuevo', \"DiasUmbral\" = 0",
                     "\"Retirada\" = true, \"Activa\" = false", "\"DiasUmbral\" = 91", "\"RepetirCadaDias\" = -1",
                     "\"Estados\" = ARRAY[2]", "\"DiaResumen\" = 1",
                     "\"PorCorreo\" = false, \"AlIniciarSesion\" = false", "\"Asunto\" = ' '", "\"Cuerpo\" = ''",
                 })
        {
            var orden = $"UPDATE \"ReglasAvisoInbound\" SET {cambio}, \"Revision\" = 2 WHERE \"Id\" = {{0}}";
            var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlRawAsync(orden, regla.Id));
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation, cambio);
        }
        foreach (var orden in new[] { "DELETE FROM \"ReglasAvisoInbound\"", "UPDATE \"ReglasAvisoInbound\" SET \"DeSerie\" = false" })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlRawAsync(orden));
            error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        }
    }

    [Fact]
    public async Task La_pausa_y_la_reanudacion_impiden_reservar_un_aviso_de_la_vigencia_anterior()
    {
        var gestorCae = await CrearGestorCaeAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, grupo) = await PrepararAsync(x);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        aviso.AgregarEntrega(regla, gestorCae, CanalAvisoInbound.Correo);
        x.Add(aviso);
        await x.SaveChangesAsync();
        foreach (var activa in new[] { false, true })
        {
            regla.CambiarEstado(activa, Dia.AddDays(1));
            await x.SaveChangesAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
                UPDATE "AvisosProgramados" SET "Estado" = 'EnCurso', "Intentos" = 1, "ReservadoEnUtc" = now() WHERE "Id" = {aviso.Id}
                """));
            error.ConstraintName.Should().Be("TR_AvisosProgramados_Regla");
        }
        var nuevo = AvisoProgramadoInbound.Programar(grupo.Id, regla, aviso.HechoId, Dia.AddDays(1));
        nuevo.AgregarEntrega(regla, gestorCae, CanalAvisoInbound.Correo);
        x.Add(nuevo);
        await x.SaveChangesAsync();
        nuevo.Reservar(DateTime.UtcNow);
        await x.SaveChangesAsync();
    }

    [Fact]
    public async Task La_base_exige_fecha_solo_en_curso_e_impide_liberar_o_duplicar_una_reserva_viva()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, grupo) = await PrepararAsync(x);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        aviso.AgregarEntrega(regla, await CrearGestorCaeAsync(_tceX.Id), CanalAvisoInbound.Correo);
        x.Add(aviso);
        await x.SaveChangesAsync();
        var sinFecha = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "Estado" = 'EnCurso', "Intentos" = 1 WHERE "Id" = {aviso.Id}
            """));
        sinFecha.ConstraintName.Should().Be("CK_AvisosProgramados_Entrega");
        foreach (var minutos in new[] { -5, 5 })
        {
            var desfase = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
                UPDATE "AvisosProgramados" SET "Estado" = 'EnCurso', "Intentos" = 1,
                    "ReservadoEnUtc" = statement_timestamp() + {minutos} * interval '1 minute' WHERE "Id" = {aviso.Id}
                """));
            desfase.ConstraintName.Should().Be("TR_AvisosProgramados_Entrega");
        }
        aviso.Reservar(DateTime.UtcNow);
        await x.SaveChangesAsync();
        var liberar = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "Estado" = 'Pendiente', "ReservadoEnUtc" = NULL WHERE "Id" = {aviso.Id}
            """));
        liberar.ConstraintName.Should().Be("TR_AvisosProgramados_Entrega");
        var conFecha = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "Estado" = 'Entregado', "EntregadoEnUtc" = now() WHERE "Id" = {aviso.Id}
            """));
        conFecha.ConstraintName.Should().Be("CK_AvisosProgramados_Entrega");
        await using var otro = Contexto(_tceX.Id, _usuarioX);
        otro.Add(AvisoProgramadoInbound.Programar(grupo.Id, regla, aviso.HechoId, Dia));
        var duplicado = await Assert.ThrowsAsync<DbUpdateException>(() => otro.SaveChangesAsync());
        Assert.IsType<PostgresException>(duplicado.InnerException).ConstraintName.Should().Be("UX_AvisosProgramados_Ocurrencia");
    }

    [Fact]
    public async Task Dos_pasadas_encuentran_el_mismo_grupo_interno_y_la_base_rechaza_otro_destino()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (_, grupo) = await PrepararAsync(x);
        await using var otro = Contexto(_tceX.Id, _usuarioX);
        var leido = await new AvisosInboundRepository(otro).ObtenerGrupoInternoAsync();
        leido!.Id.Should().Be(grupo.Id);
        var externo = await Assert.ThrowsAsync<PostgresException>(() => otro.Database.ExecuteSqlAsync($"""
            INSERT INTO "GruposDestinoAvisoInbound" ("Id", "TenantId", "Destino")
            VALUES ({IdentificadorEntidad.Nuevo()}, {_tceX.Id}, 'ContactoPublicadoTec')
            """));
        externo.ConstraintName.Should().Be("CK_GruposDestinoAvisoInbound_Interno");
        otro.Add(new GrupoDestinoAvisoInbound());
        var duplicado = await Assert.ThrowsAsync<DbUpdateException>(() => otro.SaveChangesAsync());
        Assert.IsType<PostgresException>(duplicado.InnerException).ConstraintName.Should().Be("UX_GruposDestinoAvisoInbound_Destino");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dos_programaciones_concurrentes_y_un_reintento_conservan_una_sola_entrega_por_grupo(bool resumen)
    {
        var gestorCae = await CrearGestorCaeAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, grupo) = await PrepararAsync(x, resumen);
        Guid? hecho = resumen ? null : Guid.NewGuid();
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var primero = Contexto(_tceX.Id, sistema: true);
        await using var segundo = Contexto(_tceX.Id, sistema: true);
        foreach (var contexto in new[] { primero, segundo })
        {
            (await contexto.Database.SqlQueryRaw<bool>("""
                SELECT current_user = 'cae_app_runtime' AND public.app_ctx_valido()
                    AND public.app_ctx_usuario_id() IS NULL AS "Value"
                """).SingleAsync()).Should().BeTrue();
            var candidato = AvisoProgramadoInbound.Programar(grupo.Id, regla, hecho, Dia);
            candidato.AgregarEntrega(regla, gestorCae, CanalAvisoInbound.Correo);
            contexto.Add(candidato);
        }

        var resultados = await Task.WhenAll(GuardarAsync(primero), GuardarAsync(segundo));
        resultados.Should().BeEquivalentTo(new[] { "alta", "duplicado" });

        await using var a = Contexto(_tceX.Id, sistema: true);
        await using var b = Contexto(_tceX.Id, sistema: true);
        var aviso = (await new AvisosInboundRepository(a).ObtenerAvisoAsync(grupo.Id, regla.Id, hecho, Dia))!;
        var obsoleto = (await new AvisosInboundRepository(b).ObtenerAvisoAsync(grupo.Id, regla.Id, hecho, Dia))!;
        aviso.Reservar(DateTime.UtcNow);
        await a.SaveChangesAsync();
        await EnvejecerReservaAsync(aviso.Id);
        await a.Entry(aviso).ReloadAsync();
        var ahora = DateTime.UtcNow;
        aviso.LiberarTrasFallo(ahora);
        await a.SaveChangesAsync();
        obsoleto.Reservar(ahora);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync());
        aviso.Reservar(ahora);
        await a.SaveChangesAsync();
        aviso.ConfirmarEntrega(aviso.Entregas.Single().Id, 2, DateTime.UtcNow);
        await a.SaveChangesAsync();

        var reabrir = await Assert.ThrowsAsync<PostgresException>(() => a.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "Estado" = 'Pendiente', "EntregadoEnUtc" = NULL WHERE "Id" = {aviso.Id}
            """));
        reabrir.ConstraintName.Should().Be("TR_AvisosProgramados_Entrega");
        (await new AvisosInboundRepository(a).ObtenerGrupoInternoAsync())!.Id.Should().Be(grupo.Id);
        a.Add(AvisoProgramadoInbound.Programar(grupo.Id, regla, hecho, Dia.AddDays(7)));
        if (!resumen)
            a.Add(AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia));
        await a.SaveChangesAsync();
        var entrega = await b.AvisosProgramados.AsNoTracking()
            .SingleAsync(p => p.GrupoDestinoId == grupo.Id && p.DiaPrevisto == Dia && p.HechoId == hecho);
        entrega.Id.Should().Be(aviso.Id);
        entrega.Intentos.Should().Be(2);
        entrega.Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
        entrega.ReservadoEnUtc.Should().BeNull();
        entrega.EntregadoEnUtc.Should().NotBeNull();

        static async Task<string> GuardarAsync(CaeManagerDbContext contexto)
        {
            try
            {
                await contexto.SaveChangesAsync();
                return "alta";
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "UX_AvisosProgramados_Ocurrencia" })
            {
                return "duplicado";
            }
        }
    }

    private async Task EnvejecerReservaAsync(Guid avisoId)
    {
        await using var propietario = Contexto(_tceX.Id);
        await using var transaccion = await propietario.Database.BeginTransactionAsync();
        await propietario.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AvisosProgramados" DISABLE TRIGGER "TR_AvisosProgramados_Entrega",
                DISABLE TRIGGER "TR_AvisosProgramados_Revision"
            """);
        (await propietario.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "ReservadoEnUtc" = statement_timestamp() - interval '3 hours 1 minute'
            WHERE "Id" = {avisoId} AND "Estado" = 'EnCurso'
            """)).Should().Be(1);
        await propietario.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AvisosProgramados" ENABLE TRIGGER "TR_AvisosProgramados_Entrega",
                ENABLE TRIGGER "TR_AvisosProgramados_Revision"
            """);
        await transaccion.CommitAsync();
    }

    [Fact]
    public async Task La_exportacion_incluye_las_cinco_tablas_y_la_auditoria_oculta_textos_grupo_hecho_y_destinatario()
    {
        var gestorCae = await CrearGestorCaeAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX, actor: new ActorAvisos(ActorAuditoria.Normal(_usuarioX)));
        var (regla, grupo) = await PrepararAsync(x);
        var exportables = ExportacionCompletaTenant.TiposExportables(x.Model).Select(t => t.ClrType).ToList();
        exportables.Should().Contain(new[]
        {
            typeof(ReglaAvisoTenantInbound), typeof(ReglaAvisoCentroInbound), typeof(GrupoDestinoAvisoInbound), typeof(AvisoProgramadoInbound),
            typeof(EntregaAvisoInbound),
        });
        var alta = await x.RegistrosAuditoria.SingleAsync(r => r.EntidadId == regla.Id);
        alta.ActorRealUsuarioId.Should().Be(_usuarioX);
        using var datos = JsonDocument.Parse(alta.DatosDespues!);
        foreach (var campo in new[] { "Nombre", "Asunto", "Cuerpo" })
            datos.RootElement.GetProperty(campo).GetString().Should().Be("***");

        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var tarea = Contexto(_tceX.Id, sistema: true, actor: new ActorAvisos(ActorAuditoria.Normal(null)));
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        aviso.AgregarEntrega(regla, gestorCae, CanalAvisoInbound.Correo);
        new AvisosInboundRepository(tarea).Agregar(aviso);
        await tarea.SaveChangesAsync();
        var registro = await tarea.RegistrosAuditoria.SingleAsync(r => r.EntidadId == aviso.Id);
        registro.TipoActor.Should().Be(CaeManager.Domain.Auditoria.TipoActorAuditoria.Sistema);
        using var campos = JsonDocument.Parse(registro.DatosDespues!);
        foreach (var campo in new[] { "GrupoDestinoId", "HechoId" })
            campos.RootElement.GetProperty(campo).GetString().Should().Be("***");
        var entregaId = aviso.Entregas.Single().Id;
        var entrega = await tarea.RegistrosAuditoria.SingleAsync(r => r.EntidadId == entregaId);
        using var resultado = JsonDocument.Parse(entrega.DatosDespues!);
        foreach (var campo in new[] { "AvisoId", "UsuarioId" })
            resultado.RootElement.GetProperty(campo).GetString().Should().Be("***");
    }

    [Fact]
    public async Task La_retirada_de_un_Tenant_de_demostracion_conserva_los_avisos_del_otro()
    {
        var demo = new Tenant(RetiradaTenantDemoService.NombresTenantsDeDemo[0]);
        var usuario = IdentificadorEntidad.Nuevo();
        await using (var propietario = Contexto(demo.Id))
        {
            propietario.Tenants.Add(demo);
            var rol = await propietario.Roles.SingleAsync(r => r.Name == Roles.Administrador);
            Cuenta(propietario, usuario, demo.Id, rol.Id);
            await propietario.SaveChangesAsync();
        }
        foreach (var (id, cuenta) in new[] { (demo.Id, usuario), (_tceY.Id, _usuarioY) })
        {
            await using var contexto = Contexto(id, cuenta);
            var (regla, grupo) = await PrepararAsync(contexto);
            var (centro, segundo) = await CrearCentrosAsync(id);
            regla.EditarCentrosVisibles(false, [centro], new HashSet<Guid> { centro, segundo }, Dia, visibilidadCompleta: true);
            await contexto.SaveChangesAsync();
            var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
            aviso.AgregarEntrega(regla, await CrearGestorCaeAsync(id), CanalAvisoInbound.Correo);
            contexto.Add(aviso);
            await contexto.SaveChangesAsync();
            (await contexto.ReglasAvisoCentrosInbound.AnyAsync()).Should().BeTrue();
        }
        await using (var runtime = Contexto(demo.Id, usuario))
        await using (var propietario = Contexto(demo.Id))
        {
            var validado = await RetiradaTenantDemoService.ValidarTenantRetirableAsync(runtime, demo.Id);
            await RetiradaTenantDemoService.RetirarAsync(propietario, validado, NullLogger.Instance);
        }
        await using var control = Contexto(_tceY.Id);
        foreach (var id in new[] { demo.Id, _tceY.Id })
        {
            (await control.ReglasAvisoInbound.IgnoreQueryFilters().AnyAsync(r => r.TenantId == id)).Should().Be(id == _tceY.Id);
            (await control.ReglasAvisoCentrosInbound.IgnoreQueryFilters().AnyAsync(c => c.TenantId == id)).Should().Be(id == _tceY.Id);
            (await control.GruposDestinoAvisoInbound.IgnoreQueryFilters().AnyAsync(g => g.TenantId == id)).Should().Be(id == _tceY.Id);
            (await control.AvisosProgramados.IgnoreQueryFilters().AnyAsync(a => a.TenantId == id)).Should().Be(id == _tceY.Id);
            (await control.EntregasAvisoInbound.IgnoreQueryFilters().AnyAsync(e => e.TenantId == id)).Should().Be(id == _tceY.Id);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Down_y_Up_en_vacio_y_rechazo_del_Down_con_una_regla_o_grupo_ajeno(bool soloGrupo)
    {
        var migracion = new AnadeAvisosProgramadosInbound();
        var entregas = new AnadeEntregasAvisosInternosInbound();
        await MigrarAsync(entregas.DownOperations);
        await MigrarAsync(migracion.DownOperations);
        await MigrarAsync(migracion.UpOperations);
        await MigrarAsync(entregas.UpOperations);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        if (soloGrupo)
            x.Add(new GrupoDestinoAvisoInbound());
        else
            x.Add(ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Dia, todosLosCentros: true));
        await x.SaveChangesAsync();
        await MigrarAsync(entregas.DownOperations);
        var error = await Assert.ThrowsAsync<PostgresException>(() => MigrarAsync(migracion.DownOperations));
        error.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        await MigrarAsync(entregas.UpOperations);
        (await x.GruposDestinoAvisoInbound.AnyAsync()).Should().Be(soloGrupo);
        (await x.ReglasAvisoInbound.AnyAsync()).Should().Be(!soloGrupo);
        (await x.Database.SqlQueryRaw<bool>("""
            SELECT bool_and(relforcerowsecurity) AS "Value" FROM pg_catalog.pg_class WHERE oid IN
            ('public."ReglasAvisoInbound"'::regclass, 'public."ReglasAvisoCentrosInbound"'::regclass,
             'public."GruposDestinoAvisoInbound"'::regclass, 'public."AvisosProgramados"'::regclass)
            """).SingleAsync()).Should().BeTrue();
    }

    private async Task MigrarAsync(IReadOnlyList<MigrationOperation> operaciones)
    {
        await using var propietario = Contexto(_tceY.Id);
        var comandos = propietario.GetService<IMigrationsSqlGenerator>().Generate(operaciones);
        comandos.Should().OnlyContain(c => !c.TransactionSuppressed);
        await using var transaccion = await propietario.Database.BeginTransactionAsync();
        foreach (var comando in comandos)
            await propietario.Database.ExecuteSqlRawAsync(comando.CommandText);
        await transaccion.CommitAsync();
    }

    private sealed class ActorAvisos(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
