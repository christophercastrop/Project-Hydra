using System.Data;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using ICSharpCode.SharpZipLib.Zip;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    private static readonly DateTime SolicitudUtc = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Dos_altas_concurrentes_del_mismo_contrato_compiten_incluso_si_la_primera_ya_se_envio()
    {
        await using var primera = Contexto(_propietario.Id, _administrador);
        await using var segunda = Contexto(_propietario.Id, _administrador);
        await using var transaccion = await primera.Database.BeginTransactionAsync();
        var enviada = InvitacionAltaTecInbound.Solicitar(_contratoVigente, SolicitudUtc);
        enviada.ReservarEnvio(SolicitudUtc);
        enviada.ConfirmarEnvio(SolicitudUtc);
        primera.InvitacionesAltaTecInbound.Add(enviada);
        await primera.SaveChangesAsync();

        await segunda.Database.OpenConnectionAsync();
        var pid = ((NpgsqlConnection)segunda.Database.GetDbConnection()).ProcessID;
        segunda.InvitacionesAltaTecInbound.Add(InvitacionAltaTecInbound.Solicitar(_contratoVigente, SolicitudUtc));
        var competidora = segunda.SaveChangesAsync();

        // Observar la espera por la primera transacción antes de confirmarla evita dos altas secuenciales.
        var bloqueada = false;
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!competidora.IsCompleted && !plazo.IsCancellationRequested)
        {
            bloqueada = await primera.Database.SqlQuery<bool>(
                $"""SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS "Value" """).SingleAsync();
            if (bloqueada) break;
            await Task.Delay(20);
        }
        await transaccion.CommitAsync();

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => competidora);
        var causa = Assert.IsType<PostgresException>(error.InnerException);
        causa.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        causa.ConstraintName.Should().Be("UX_InvitacionesAltaTecInbound_Contrato");
        bloqueada.Should().BeTrue();
        (await primera.InvitacionesAltaTecInbound.AsNoTracking().SingleAsync()).Id.Should().Be(enviada.Id);
    }

    [Fact]
    public async Task La_version_impide_reservar_dos_veces_y_la_invitacion_dura_hasta_el_borrado_fisico_del_contrato()
    {
        await using var db = Contexto(_propietario.Id, _administrador);
        var invitacion = InvitacionAltaTecInbound.Solicitar(_contratoCaducado, SolicitudUtc);
        db.InvitacionesAltaTecInbound.Add(invitacion);
        await db.SaveChangesAsync();
        await using var otro = Contexto(_propietario.Id, _administrador);
        var anterior = await otro.InvitacionesAltaTecInbound.SingleAsync();
        invitacion.ReservarEnvio(SolicitudUtc);
        await db.SaveChangesAsync();
        invitacion.Version.Should().NotBe(anterior.Version);
        anterior.ReservarEnvio(SolicitudUtc);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => otro.SaveChangesAsync());

        invitacion.ConfirmarFalloSinEnvio();
        await db.SaveChangesAsync();
        invitacion.ReservarReintentoManual(SolicitudUtc.AddMinutes(1));
        await db.SaveChangesAsync();
        invitacion.ConfirmarEnvio(SolicitudUtc.AddMinutes(2));
        await db.SaveChangesAsync();
        (await db.ContratosAcceso.SingleAsync(c => c.Id == _contratoCaducado)).MarcarComoEliminado(_administrador);
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();
        (await db.ContratosAcceso.AnyAsync(c => c.Id == _contratoCaducado)).Should().BeFalse();
        var fila = await db.InvitacionesAltaTecInbound.SingleAsync();
        fila.ContratoAccesoId.Should().Be(_contratoCaducado);
        fila.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Enviada);
        fila.Intentos.Should().Be(2);
        fila.UltimoIntentoEnUtc.Should().Be(SolicitudUtc.AddMinutes(1));
        fila.EnviadaEnUtc.Should().Be(SolicitudUtc.AddMinutes(2));

        // El borrado físico solo lo puede hacer la conexión de mantenimiento de la base de pruebas.
        await using var mantenimiento = Contexto(_propietario.Id);
        (await mantenimiento.ContratosAcceso.IgnoreQueryFilters()
            .Where(c => c.Id == _contratoCaducado).ExecuteDeleteAsync()).Should().Be(1);
        (await db.InvitacionesAltaTecInbound.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task El_disparador_admite_las_transiciones_de_la_entidad_y_rechaza_saltos_retrocesos_y_reescrituras()
    {
        await using var db = Contexto(_propietario.Id, _administrador);
        var invitacion = InvitacionAltaTecInbound.Solicitar(_contratoVigente, SolicitudUtc);
        db.InvitacionesAltaTecInbound.Add(invitacion);

        async Task GuardarYRenovarSoloVersion()
        {
            (await db.SaveChangesAsync()).Should().Be(1);
            var version = invitacion.Version;
            db.Entry(invitacion).Property(i => i.Version).IsModified = true;
            (await db.SaveChangesAsync()).Should().Be(1);
            invitacion.Version.Should().NotBe(version);
        }

        // Cada destino cumple el CHECK por sí solo. Solo la comparación con la fila anterior puede rechazarlo.
        async Task Rechazar(string estado, int intentos, DateTime? intento, DateTime? enviadaEn = null)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE public."InvitacionesAltaTecInbound"
                SET "Estado" = {estado}, "Intentos" = {intentos}, "UltimoIntentoEnUtc" = {intento}, "EnviadaEnUtc" = {enviadaEn}
                WHERE "Id" = {invitacion.Id}
                """));
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            error.ConstraintName.Should().Be("TR_InvitacionesAltaTecInbound_SoloAvanza");
        }

        var primero = SolicitudUtc.AddMinutes(1);
        var segundo = SolicitudUtc.AddMinutes(2);
        var envio = SolicitudUtc.AddMinutes(3);
        await GuardarYRenovarSoloVersion();
        await Rechazar("Enviada", 1, primero, envio);
        await Rechazar("Fallida", 1, primero);
        await Rechazar("ResultadoIncierto", 2, primero);

        invitacion.ReservarEnvio(primero);
        await GuardarYRenovarSoloVersion();
        await Rechazar("Pendiente", 0, null);
        await Rechazar("ResultadoIncierto", 1, segundo);
        await Rechazar("ResultadoIncierto", 2, primero);
        await Rechazar("Fallida", 1, segundo);
        await Rechazar("Enviada", 1, segundo, envio);

        invitacion.ConfirmarFalloSinEnvio();
        await GuardarYRenovarSoloVersion();
        await Rechazar("Pendiente", 0, null);
        await Rechazar("Enviada", 1, primero, envio);
        await Rechazar("ResultadoIncierto", 1, segundo);
        await Rechazar("ResultadoIncierto", 2, SolicitudUtc);

        invitacion.ReservarReintentoManual(segundo);
        await GuardarYRenovarSoloVersion();
        await Rechazar("ResultadoIncierto", 1, segundo);
        await Rechazar("Fallida", 1, segundo);
        await Rechazar("Enviada", 1, segundo, envio);

        invitacion.ConfirmarEnvio(envio);
        await GuardarYRenovarSoloVersion();
        await Rechazar("Pendiente", 0, null);
        await Rechazar("ResultadoIncierto", 2, segundo);
        await Rechazar("Fallida", 2, segundo);
        await Rechazar("Enviada", 1, segundo, envio);
        await Rechazar("Enviada", 2, primero, envio);
        await Rechazar("Enviada", 2, segundo, segundo);
    }

    [Fact]
    public async Task La_RLS_aisla_lecturas_y_escrituras_y_la_FK_exige_el_mismo_Tenant_propietario()
    {
        await using var db = Contexto(_propietario.Id, _administrador);
        await using var otro = Contexto(_ajeno.Id, _administradorAjeno);
        Task<int> Insertar(Guid tenant, Guid contrato) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public."InvitacionesAltaTecInbound"
                ("Id", "TenantId", "ContratoAccesoId", "Estado", "SolicitadaEnUtc", "Intentos", "Version")
            VALUES ({IdentificadorEntidad.Nuevo()}, {tenant}, {contrato}, 'Pendiente', {SolicitudUtc}, 0, {Guid.NewGuid()})
            """);

        // La pareja ajena es válida para la FK. La pareja mixta pasa la RLS y solo la rechaza la FK.
        var rls = await Assert.ThrowsAsync<PostgresException>(() => Insertar(_ajeno.Id, _contratoAjeno));
        rls.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        var fk = await Assert.ThrowsAsync<PostgresException>(() => Insertar(_propietario.Id, _contratoAjeno));
        fk.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        fk.ConstraintName.Should().Be("FK_InvitacionesAltaTecInbound_Contrato");
        (await Insertar(_propietario.Id, _contratoVigente)).Should().Be(1);

        otro.InvitacionesAltaTecInbound.Add(InvitacionAltaTecInbound.Solicitar(_contratoAjeno, SolicitudUtc));
        await otro.SaveChangesAsync();
        (await db.InvitacionesAltaTecInbound.IgnoreQueryFilters().SingleAsync()).ContratoAccesoId.Should().Be(_contratoVigente);
        (await otro.InvitacionesAltaTecInbound.IgnoreQueryFilters().SingleAsync()).ContratoAccesoId.Should().Be(_contratoAjeno);
        (await db.Database.ExecuteSqlRawAsync("""UPDATE public."InvitacionesAltaTecInbound" SET "Version" = "Version" """))
            .Should().Be(1);
    }

    [Fact]
    public async Task El_CHECK_rechaza_estados_contadores_y_fechas_incoherentes_incluso_con_nulos()
    {
        await using var db = Contexto(_propietario.Id, _administrador);

        // En INSERT el disparador de transiciones no interviene y se observa el CHECK de la fila.
        async Task Rechazar(string estado, int intentos, DateTime? intento, DateTime? envio)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO public."InvitacionesAltaTecInbound"
                    ("Id", "TenantId", "ContratoAccesoId", "Estado", "SolicitadaEnUtc",
                     "Intentos", "UltimoIntentoEnUtc", "EnviadaEnUtc", "Version")
                VALUES ({IdentificadorEntidad.Nuevo()}, {_propietario.Id}, {_contratoVigente}, {estado}, {SolicitudUtc},
                        {intentos}, {intento}, {envio}, {Guid.NewGuid()})
                """));
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            error.ConstraintName.Should().Be("CK_InvitacionesAltaTecInbound_Estado");
        }

        await Rechazar("Desconocida", 1, SolicitudUtc, null);
        await Rechazar("Pendiente", 1, null, null);
        await Rechazar("Pendiente", 0, SolicitudUtc, null);
        await Rechazar("Fallida", -1, SolicitudUtc, null);
        await Rechazar("Fallida", 0, SolicitudUtc, null);
        await Rechazar("ResultadoIncierto", 1, null, null);
        await Rechazar("ResultadoIncierto", 1, SolicitudUtc.AddSeconds(-1), null);
        await Rechazar("Fallida", 1, SolicitudUtc, SolicitudUtc);
        await Rechazar("Enviada", 1, SolicitudUtc, null);
        await Rechazar("Enviada", 1, SolicitudUtc.AddSeconds(1), SolicitudUtc);
    }

    [Fact]
    public async Task Solo_runtime_lee_inserta_y_actualiza_las_columnas_de_transicion_con_RLS_forzada()
    {
        await using var db = Contexto(_propietario.Id, _administrador);
        (await db.Database.SqlQueryRaw<bool>("""
            SELECT current_user = 'cae_app_runtime' AND c.relrowsecurity AND c.relforcerowsecurity
                AND p.polqual IS NOT NULL AND p.polwithcheck IS NOT NULL
                AND has_table_privilege(c.oid, 'SELECT') AND has_table_privilege(c.oid, 'INSERT')
                AND NOT has_table_privilege(c.oid, 'UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER, MAINTAIN')
                AND NOT has_any_column_privilege(c.oid, 'REFERENCES') AS "Value"
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_policy p ON p.polrelid = c.oid
            WHERE c.oid = 'public."InvitacionesAltaTecInbound"'::regclass AND p.polname = 'aislamiento_tenant'
            """).SingleAsync()).Should().BeTrue();

        var modificables = await db.Database.SqlQueryRaw<string>("""
            SELECT attname::text AS "Value" FROM pg_catalog.pg_attribute
            WHERE attrelid = 'public."InvitacionesAltaTecInbound"'::regclass AND attnum > 0 AND NOT attisdropped
                AND has_column_privilege(attrelid, attnum, 'UPDATE')
            """).ToListAsync();
        modificables.Should().BeEquivalentTo("Estado", "UltimoIntentoEnUtc", "EnviadaEnUtc", "Intentos", "Version");

        (await db.Database.SqlQueryRaw<bool>("""
            SELECT NOT p.prosecdef AND p.proconfig = ARRAY['search_path=pg_catalog, pg_temp']
                AND NOT has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE')
                AND NOT has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE')
                AND NOT has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE') AS "Value"
            FROM pg_catalog.pg_proc p WHERE p.oid = 'public.invitacion_alta_tec_inbound_solo_avanza()'::regprocedure
            """).SingleAsync()).Should().BeTrue();

        foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
        {
            (await db.Database.SqlQuery<bool>($"""
                SELECT has_any_column_privilege({rol}::name, oid, 'SELECT, INSERT, UPDATE, REFERENCES')
                    OR has_table_privilege({rol}::name, oid, 'DELETE, TRUNCATE, TRIGGER, MAINTAIN') AS "Value"
                FROM pg_catalog.pg_class WHERE oid = 'public."InvitacionesAltaTecInbound"'::regclass
                """).SingleAsync()).Should().BeFalse("ni {0} ni PUBLIC deben recibir permisos", rol);
        }
    }

    [Fact]
    public async Task La_auditoria_y_la_exportacion_de_la_invitacion_no_duplican_el_contacto_del_contrato()
    {
        const string nombre = "Persona de contacto";
        const string correo = "prueba@example.com";
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, _propietario.Id, papel: PapelActivo.TenantDeOrigen);
        await using var db = ContextoAuditado(tenant, usuario, _administrador);
        var contrato = await db.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        contrato.EstablecerContacto(nombre, correo);
        var invitacion = InvitacionAltaTecInbound.Solicitar(contrato.Id, SolicitudUtc);
        db.InvitacionesAltaTecInbound.Add(invitacion);
        await db.SaveChangesAsync();

        var traza = await db.RegistrosAuditoria.AsNoTracking().SingleAsync(r => r.EntidadId == invitacion.Id);
        traza.DatosDespues.Should().Contain(contrato.Id.ToString()).And.NotContain(nombre).And.NotContain(correo);

        using var ambito = AmbitoTenantExplicito.Establecer(_propietario.Id);
        await using var lectura = Contexto(_propietario.Id, _administrador);
        using var destino = new MemoryStream();
        var clave = Guid.NewGuid().ToString("N");
        await ExportacionCompletaTenant.GenerarParaSolicitudAsync(
            lectura, new AlmacenamientoConPdfMinimoFalso(), _propietario.Id, clave, destino);
        destino.Position = 0;
        using var zip = new ZipFile(destino, leaveOpen: true) { Password = clave };
        using var datos = await JsonDocument.ParseAsync(zip.GetInputStream(zip.GetEntry("datos/InvitacionAltaTecInbound.json")));
        var fila = datos.RootElement.EnumerateArray().Single();
        fila.GetProperty("Id").GetGuid().Should().Be(invitacion.Id);
        fila.GetRawText().Should().NotContain(nombre).And.NotContain(correo);
        fila.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "Id", "TenantId", "ContratoAccesoId", "Estado", "SolicitadaEnUtc", "UltimoIntentoEnUtc", "EnviadaEnUtc", "Intentos", "Version");
    }

    [Fact]
    public async Task El_Down_solo_pasa_en_READ_COMMITTED_y_sin_invitaciones_de_ningun_Tenant_propietario()
    {
        var aislamiento = await Assert.ThrowsAsync<PostgresException>(() => RevertirInvitacionesAsync(IsolationLevel.RepeatableRead));
        aislamiento.SqlState.Should().Be("25000");
        await RevertirInvitacionesAsync(IsolationLevel.ReadCommitted);

        await using var otro = Contexto(_ajeno.Id, _administradorAjeno);
        var invitacion = InvitacionAltaTecInbound.Solicitar(_contratoAjeno, SolicitudUtc);
        otro.InvitacionesAltaTecInbound.Add(invitacion);
        await otro.SaveChangesAsync();
        var datos = await Assert.ThrowsAsync<PostgresException>(() => RevertirInvitacionesAsync(IsolationLevel.ReadCommitted));
        datos.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        datos.MessageText.Should().Contain("No se pueden descartar las invitaciones");
        (await otro.InvitacionesAltaTecInbound.AsNoTracking().SingleAsync()).Id.Should().Be(invitacion.Id);
        (await otro.Database.SqlQueryRaw<bool>("""
            SELECT relforcerowsecurity AS "Value" FROM pg_catalog.pg_class
            WHERE oid = 'public."InvitacionesAltaTecInbound"'::regclass
            """).SingleAsync()).Should().BeTrue();
    }

    private async Task RevertirInvitacionesAsync(IsolationLevel aislamiento)
    {
        await using var db = Contexto(_propietario.Id);
        var comandos = db.GetService<IMigrationsSqlGenerator>()
            .Generate(new AnadeInvitacionesAltaTecInbound().DownOperations, db.Model);
        comandos.Should().OnlyContain(c => !c.TransactionSuppressed);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync(aislamiento);
        // El rol efímero y el cambio de propietario se deshacen junto con el Down, también si falla.
        var rol = "prueba_down_invitaciones_" + Guid.NewGuid().ToString("N");
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _propietario.Id, local: true, transaccion: transaccion);
        await using var preparar = new NpgsqlCommand($"""
            CREATE ROLE {rol} NOLOGIN NOSUPERUSER NOBYPASSRLS;
            GRANT cae_app_runtime TO {rol};
            ALTER TABLE public."InvitacionesAltaTecInbound" OWNER TO {rol};
            ALTER FUNCTION public.invitacion_alta_tec_inbound_solo_avanza() OWNER TO {rol};
            SET LOCAL ROLE {rol};
            """, conexion, transaccion);
        await preparar.ExecuteNonQueryAsync();

        await using var visible = new NpgsqlCommand("""
            SELECT public.app_ctx_tenant_id() = @tenant
                AND pg_catalog.row_security_active('public."InvitacionesAltaTecInbound"'::regclass)
                AND NOT EXISTS (SELECT 1 FROM public."InvitacionesAltaTecInbound")
            """, conexion, transaccion);
        visible.Parameters.AddWithValue("tenant", _propietario.Id);
        (await visible.ExecuteScalarAsync()).Should().Be(true);
        foreach (var comando in comandos)
        {
            await using var ejecutar = new NpgsqlCommand(comando.CommandText, conexion, transaccion);
            await ejecutar.ExecuteNonQueryAsync();
        }
        await using var eliminada = new NpgsqlCommand("""
            SELECT to_regclass('public."InvitacionesAltaTecInbound"') IS NULL
                AND to_regprocedure('public.invitacion_alta_tec_inbound_solo_avanza()') IS NULL
            """, conexion, transaccion);
        (await eliminada.ExecuteScalarAsync()).Should().Be(true);
        await transaccion.RollbackAsync();
    }
}
