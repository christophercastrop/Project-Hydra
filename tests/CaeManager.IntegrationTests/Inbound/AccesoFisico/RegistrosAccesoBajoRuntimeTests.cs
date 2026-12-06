using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

/// <summary>
/// Bitácora de acceso físico (AF-06a) bajo <c>cae_app_runtime</c> con contexto firmado. X e Y son dos Tenants TCE, cada uno
/// con su Centro, su contrato de acceso, su Empresa contratista y la credencial que emitió al mismo Trabajador del Tenant TEC
/// T. Lo que prueba la base: RegistrosAcceso tiene RLS forzada con la política de aislamiento; el runtime solo lee e inserta,
/// y Soporte y aprovisionamiento no tocan la tabla; el trigger rechaza UPDATE y DELETE aunque alguien conceda el privilegio
/// (y UPDATE también al propietario), y solo deja borrar a un superusuario (la retirada del Tenant de demo); la clave de
/// idempotencia es única por Tenant; los CHECK impiden dos o ningún actor, sin conexión sin fecha de datos y una salida
/// automática, que espera a AF-10. Desde IN-44 (parte 2b2), cada fila cita la participación de su Empresa contratista en el
/// contrato: la base la rellena o rechaza la fila.
/// </summary>
public class RegistrosAccesoBajoRuntimeTests : IAsyncLifetime
{
    private const string MensajeTrigger = "solo inserción";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Tenant _tecT = new("Tenant TEC T");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private RegistroAcceso.LugarRegistroAcceso _lugarX = null!;
    private RegistroAcceso.LugarRegistroAcceso _lugarY = null!;
    private Guid _credencialX;
    private Guid _credencialY;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tceX, _tceY, _tecT);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.GestorCae]);
            await contexto.SaveChangesAsync();
        }

        (_lugarX, _credencialX) = await SembrarAsync(_tceX, _usuarioX);
        (_lugarY, _credencialY) = await SembrarAsync(_tceY, _usuarioY);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task RegistrosAcceso_tiene_RLS_forzada_con_la_politica_de_aislamiento()
    {
        await using var propietario = await AbrirPropietarioAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   (SELECT array_agg(p.polname::text ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = 'public."RegistrosAcceso"'::regclass;
            """, propietario);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeTrue("ENABLE ROW LEVEL SECURITY");
        lector.GetBoolean(1).Should().BeTrue("FORCE ROW LEVEL SECURITY");
        lector.GetFieldValue<string[]>(2).Should().Equal("aislamiento_tenant");
    }

    [Fact]
    public async Task El_runtime_solo_lee_e_inserta_y_Soporte_y_aprovisionamiento_no_tocan_la_tabla()
    {
        await using var propietario = await AbrirPropietarioAsync();

        async Task<bool> Tabla(string rol, string privilegio)
        {
            await using var orden = new NpgsqlCommand(
                "SELECT has_table_privilege(@rol, 'public.\"RegistrosAcceso\"', @privilegio)", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("privilegio", privilegio);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        // has_table_privilege no ve los GRANT de columna: un GRANT SELECT ("SujetoNombre") a Soporte pasaría sin esto.
        async Task<bool> AlgunaColumna(string rol, string privilegio)
        {
            await using var orden = new NpgsqlCommand(
                "SELECT has_any_column_privilege(@rol, 'public.\"RegistrosAcceso\"', @privilegio)", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("privilegio", privilegio);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        (await Tabla("cae_app_runtime", "SELECT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", "INSERT")).Should().BeTrue();
        foreach (var privilegio in new[] { "UPDATE", "DELETE", "TRUNCATE" })
            (await Tabla("cae_app_runtime", privilegio)).Should().BeFalse($"{privilegio}: la bitácora es de solo inserción");
        (await AlgunaColumna("cae_app_runtime", "UPDATE")).Should().BeFalse("tampoco un UPDATE de columna");
        foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
        {
            foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
                (await Tabla(rol, privilegio)).Should().BeFalse($"{rol}: {privilegio}; nombre de Trabajadores de otro Tenant");
            foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE" })
                (await AlgunaColumna(rol, privilegio)).Should().BeFalse($"{rol}: {privilegio} de columna; nombre de Trabajadores de otro Tenant");
        }

        // Y de verdad bajo runtime con contexto firmado.
        await RegistrarAsync(_tceX, _usuarioX, _lugarX, _credencialX);
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        foreach (var sentencia in new[]
                 {
                     "DELETE FROM \"RegistrosAcceso\"",
                     "UPDATE \"RegistrosAcceso\" SET \"Tipo\" = 'Salida'",
                 })
        {
            (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(sentencia)).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sentencia);
        }
    }

    [Fact]
    public async Task El_trigger_rechaza_UPDATE_y_DELETE_aunque_el_runtime_tuviera_el_privilegio()
    {
        await RegistrarAsync(_tceX, _usuarioX, _lugarX, _credencialX);
        await using (var propietario = await AbrirPropietarioAsync())
        await using (var conceder = new NpgsqlCommand(
                         "GRANT UPDATE, DELETE ON TABLE public.\"RegistrosAcceso\" TO cae_app_runtime", propietario))
            await conceder.ExecuteNonQueryAsync();

        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        foreach (var sentencia in new[]
                 {
                     "UPDATE \"RegistrosAcceso\" SET \"Tipo\" = 'Salida'",
                     "DELETE FROM \"RegistrosAcceso\"",
                 })
        {
            var fallo = (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(sentencia))
                .Should().ThrowAsync<PostgresException>()).Which;
            fallo.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sentencia);
            fallo.MessageText.Should().Contain(MensajeTrigger, "lo rechaza el trigger, no la falta de GRANT");
        }

        (await contexto.RegistrosAcceso.CountAsync()).Should().Be(1, "la fila sigue intacta");
    }

    [Fact]
    public async Task El_propietario_tampoco_reescribe_una_fila_y_solo_un_superusuario_borra_para_retirar_el_Tenant_de_demo()
    {
        var id = await RegistrarAsync(_tceX, _usuarioX, _lugarX, _credencialX);
        await using var propietario = await AbrirPropietarioAsync();

        await using (var orden = new NpgsqlCommand("UPDATE \"RegistrosAcceso\" SET \"SujetoNombre\" = 'Otro nombre'", propietario))
        {
            var fallo = (await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>()).Which;
            fallo.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            fallo.MessageText.Should().Contain(MensajeTrigger, "una corrección es otra fila, también para el propietario");
        }

        await using (var esSuper = new NpgsqlCommand("SELECT rolsuper FROM pg_roles WHERE rolname = current_user", propietario))
            ((bool)(await esSuper.ExecuteScalarAsync())!).Should().BeTrue(
                "guarda del instrumento: el propietario de las pruebas es superusuario, como la identidad de bootstrap de la retirada");

        await using (var borrar = new NpgsqlCommand("DELETE FROM \"RegistrosAcceso\" WHERE \"Id\" = @id", propietario))
        {
            borrar.Parameters.AddWithValue("id", id);
            (await borrar.ExecuteNonQueryAsync()).Should().Be(1, "RetiradaTenantDemoService borra las filas del Tenant de demo");
        }
    }

    [Fact]
    public async Task Dos_Tenants_TCE_registran_al_mismo_Trabajador_y_ninguno_ve_el_registro_del_otro()
    {
        var deX = await RegistrarAsync(_tceX, _usuarioX, _lugarX, _credencialX);
        var deY = await RegistrarAsync(_tceY, _usuarioY, _lugarY, _credencialY);

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.RegistrosAcceso.IgnoreQueryFilters().Select(r => r.Id).ToListAsync())
                .Should().Equal([deX], "RLS, sin el filtro de EF: solo el propio");
            (await contexto.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM \"RegistrosAcceso\"").SingleAsync())
                .Should().Be(1);
        }

        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
            (await contexto.RegistrosAcceso.IgnoreQueryFilters().Select(r => r.Id).ToListAsync())
                .Should().Equal([deY], "el otro Tenant TCE ve solo el suyo, aunque el Trabajador sea el mismo");
    }

    [Fact]
    public async Task El_runtime_no_inserta_en_otro_Tenant_aunque_lo_ponga_a_mano()
    {
        // La fila cita la participación del Tenant Y, leída con el propietario. Sin ella, TR_RegistrosAcceso_Participacion
        // (BEFORE INSERT, antes del WITH CHECK) no la encontraría bajo la RLS del Tenant X y rechazaría él con 23503: el
        // cruce seguiría cerrado, pero este test dejaría de probar la política.
        await using var propietario = await AbrirPropietarioAsync();
        Guid participacionY;
        await using (var orden = new NpgsqlCommand(
                         """SELECT "Id" FROM "ParticipacionesContratoAcceso" WHERE "ContratoAccesoId" = @contrato;""", propietario))
        {
            orden.Parameters.AddWithValue("contrato", _lugarY.ContratoAccesoId);
            participacionY = (Guid)(await orden.ExecuteScalarAsync())!;
        }

        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var sentencia = $"""
            INSERT INTO "RegistrosAcceso"
                ("Id", "TenantId", "CentroId", "ContratoAccesoId", "EmpresaContratistaId", "ParticipacionContratoAccesoId",
                 "CredencialId", "TenantOrigenId", "TrabajadorOrigenId", "SujetoNombre", "Tipo", "Medio", "VeredictoAlRegistrar",
                 "OcurridoEnUtc", "RegistradoEnUtc", "RegistradoPorUsuarioId", "ClaveIdempotencia")
            VALUES (gen_random_uuid(), '{_tceY.Id}', '{_lugarY.CentroId}', '{_lugarY.ContratoAccesoId}', '{_lugarY.EmpresaContratistaId}',
                    '{participacionY}', '{_credencialY}', '{_tecT.Id}', '{_trabajador}', 'Ana', 'Entrada', 'PorteriaWeb', 'Autorizado',
                    now(), now(), '{_usuarioX}', gen_random_uuid())
            """;

        (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(sentencia)).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "WITH CHECK de aislamiento_tenant");

        await using var cuenta = new NpgsqlCommand("""SELECT count(*) FROM "RegistrosAcceso";""", propietario);
        ((long)(await cuenta.ExecuteScalarAsync())!).Should().Be(0, "no queda ninguna fila, tampoco en el Tenant Y");
    }

    [Fact]
    public async Task La_clave_de_idempotencia_es_unica_por_Tenant()
    {
        var clave = Guid.NewGuid();
        await RegistrarAsync(_tceX, _usuarioX, _lugarX, _credencialX, clave);

        var repetida = async () => await RegistrarAsync(_tceX, _usuarioX, _lugarX, _credencialX, clave);

        (await repetida.Should().ThrowAsync<DbUpdateException>()).Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        (await RegistrarAsync(_tceY, _usuarioY, _lugarY, _credencialY, clave)).Should().NotBe(Guid.Empty,
            "otro Tenant puede usar la misma clave: el índice es (TenantId, ClaveIdempotencia)");
    }

    [Fact]
    public async Task Los_CHECK_impiden_dos_o_ningun_actor_sin_conexion_sin_fecha_salida_automatica_y_origen_en_el_propio_Tenant()
    {
        await using var propietario = await AbrirPropietarioAsync();

        async Task<string> Insertar(string tipo, string medio, bool conUsuario, bool conPunto, bool conFecha, Guid? tenantOrigen = null)
        {
            await using var orden = new NpgsqlCommand(
                """
                INSERT INTO "RegistrosAcceso"
                    ("Id", "TenantId", "CentroId", "ContratoAccesoId", "EmpresaContratistaId", "CredencialId", "TenantOrigenId",
                     "TrabajadorOrigenId", "SujetoNombre", "Tipo", "Medio", "VeredictoAlRegistrar", "OcurridoEnUtc", "RegistradoEnUtc",
                     "RegistradoPorUsuarioId", "PuntoDeAccesoId", "ClaveIdempotencia", "FechaDatosInstantaneaUtc")
                VALUES (gen_random_uuid(), @tenant, @centro, @contrato, @empresa, @credencial, @origen, @trabajador, 'Ana',
                        @tipo, @medio, 'Autorizado', now(), now(), @usuario, @punto, gen_random_uuid(), @fecha);
                """, propietario);
            orden.Parameters.AddWithValue("tenant", _tceX.Id);
            orden.Parameters.AddWithValue("centro", _lugarX.CentroId);
            orden.Parameters.AddWithValue("contrato", _lugarX.ContratoAccesoId);
            orden.Parameters.AddWithValue("empresa", _lugarX.EmpresaContratistaId);
            orden.Parameters.AddWithValue("credencial", _credencialX);
            orden.Parameters.AddWithValue("origen", tenantOrigen ?? _tecT.Id);
            orden.Parameters.AddWithValue("trabajador", _trabajador);
            orden.Parameters.AddWithValue("tipo", tipo);
            orden.Parameters.AddWithValue("medio", medio);
            orden.Parameters.AddWithValue("usuario", conUsuario ? _usuarioX : DBNull.Value);
            orden.Parameters.AddWithValue("punto", conPunto ? Guid.NewGuid() : DBNull.Value);
            orden.Parameters.AddWithValue("fecha", conFecha ? DateTime.UtcNow : DBNull.Value);
            var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
            fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            return fallo.Which.ConstraintName!;
        }

        (await Insertar("Entrada", "PorteriaWeb", true, true, false)).Should().Be("CK_RegistrosAcceso_QuienRegistraUnoSolo");
        (await Insertar("Entrada", "PorteriaWeb", false, false, false)).Should().Be("CK_RegistrosAcceso_QuienRegistraUnoSolo",
            "sin persona ni punto de acceso no hay quien responda del registro");
        (await Insertar("SalidaAutomatica", "PorteriaWeb", true, false, false)).Should().Be("CK_RegistrosAcceso_TipoValido",
            "la salida automática espera a que AF-10 fije su Medio y su actor, aunque llegue con un usuario");
        (await Insertar("Entrada", "SinConexion", true, false, false)).Should().Be("CK_RegistrosAcceso_SinConexionConFechaDeDatos");
        (await Insertar("Entrada", "PorteriaWeb", true, false, false, _tceX.Id)).Should().Be("CK_RegistrosAcceso_OrigenEnOtroTenant");
        (await Insertar("Rota", "PorteriaWeb", true, false, false)).Should().Be("CK_RegistrosAcceso_TipoValido");
        (await Insertar("Entrada", "Paloma", true, false, false)).Should().Be("CK_RegistrosAcceso_MedioValido");
    }

    [Fact]
    public async Task El_lugar_y_la_procedencia_tienen_que_ser_los_del_contrato_y_los_de_la_credencial()
    {
        // Otra Empresa y otro Centro del mismo Tenant TCE X, para que solo falle la coherencia y no el aislamiento.
        Guid otroCentro, otraEmpresa;
        await using (var contexto = Contexto(_tceX.Id))
        {
            var cliente = Empresa.CrearComoCliente("Otro cliente empresarial", "B10380210", false, null, null);
            var empresa = new Empresa("Otra contratista S.L.", "B10380202");
            var centro = new Centro(cliente.Id, cliente.Id, "Otra nave");
            contexto.Empresas.AddRange(cliente, empresa);
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            (otroCentro, otraEmpresa) = (centro.Id, empresa.Id);
        }

        await using var propietario = await AbrirPropietarioAsync();

        async Task<string> Insertar(Guid centro, Guid empresa, Guid tenantOrigen, Guid trabajador)
        {
            await using var orden = new NpgsqlCommand(
                """
                INSERT INTO "RegistrosAcceso"
                    ("Id", "TenantId", "CentroId", "ContratoAccesoId", "EmpresaContratistaId", "CredencialId", "TenantOrigenId",
                     "TrabajadorOrigenId", "SujetoNombre", "Tipo", "Medio", "VeredictoAlRegistrar", "OcurridoEnUtc", "RegistradoEnUtc",
                     "RegistradoPorUsuarioId", "ClaveIdempotencia")
                VALUES (gen_random_uuid(), @tenant, @centro, @contrato, @empresa, @credencial, @origen, @trabajador, 'Ana',
                        'Entrada', 'PorteriaWeb', 'Autorizado', now(), now(), @usuario, gen_random_uuid());
                """, propietario);
            orden.Parameters.AddWithValue("tenant", _tceX.Id);
            orden.Parameters.AddWithValue("centro", centro);
            orden.Parameters.AddWithValue("contrato", _lugarX.ContratoAccesoId);
            orden.Parameters.AddWithValue("empresa", empresa);
            orden.Parameters.AddWithValue("credencial", _credencialX);
            orden.Parameters.AddWithValue("origen", tenantOrigen);
            orden.Parameters.AddWithValue("trabajador", trabajador);
            orden.Parameters.AddWithValue("usuario", _usuarioX);
            var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
            fallo.Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
            return fallo.Which.ConstraintName!;
        }

        var (centroX, empresaX) = (_lugarX.CentroId, _lugarX.EmpresaContratistaId);
        (await Insertar(otroCentro, empresaX, _tecT.Id, _trabajador)).Should().Contain("ContratosAcceso",
            "el Centro tiene que ser el del contrato");
        (await Insertar(centroX, otraEmpresa, _tecT.Id, _trabajador)).Should().Be(RegistroAccesoConfiguration.FkParticipacion,
            "la Empresa contratista tiene que participar en el contrato");
        (await Insertar(centroX, empresaX, _tceY.Id, _trabajador)).Should().Contain("CredencialesAcceso",
            "el Tenant TEC de origen tiene que ser el de la credencial");
        (await Insertar(centroX, empresaX, _tecT.Id, Guid.NewGuid())).Should().Contain("CredencialesAcceso",
            "el Trabajador tiene que ser el de la credencial");
    }

    [Fact]
    public async Task Un_registro_del_Tenant_X_no_apunta_al_contrato_ni_a_la_credencial_del_Tenant_Y()
    {
        // Bajo el propietario superusuario la RLS no actúa: solo quedan las FK compuestas con TenantId.
        await using var propietario = await AbrirPropietarioAsync();

        async Task<string> Insertar(RegistroAcceso.LugarRegistroAcceso lugar, Guid credencial)
        {
            await using var orden = new NpgsqlCommand(
                """
                INSERT INTO "RegistrosAcceso"
                    ("Id", "TenantId", "CentroId", "ContratoAccesoId", "EmpresaContratistaId", "CredencialId", "TenantOrigenId",
                     "TrabajadorOrigenId", "SujetoNombre", "Tipo", "Medio", "VeredictoAlRegistrar", "OcurridoEnUtc", "RegistradoEnUtc",
                     "RegistradoPorUsuarioId", "ClaveIdempotencia")
                VALUES (gen_random_uuid(), @tenant, @centro, @contrato, @empresa, @credencial, @origen, @trabajador, 'Ana',
                        'Entrada', 'PorteriaWeb', 'Autorizado', now(), now(), @usuario, gen_random_uuid());
                """, propietario);
            orden.Parameters.AddWithValue("tenant", _tceX.Id);
            orden.Parameters.AddWithValue("centro", lugar.CentroId);
            orden.Parameters.AddWithValue("contrato", lugar.ContratoAccesoId);
            orden.Parameters.AddWithValue("empresa", lugar.EmpresaContratistaId);
            orden.Parameters.AddWithValue("credencial", credencial);
            orden.Parameters.AddWithValue("origen", _tecT.Id);
            orden.Parameters.AddWithValue("trabajador", _trabajador);
            orden.Parameters.AddWithValue("usuario", _usuarioX);
            var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
            fallo.Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
            return fallo.Which.ConstraintName!;
        }

        // El Centro, el contrato y la Empresa contratista del Tenant Y no casan con TenantId del Tenant X. El primero en
        // rechazar es el disparador, que busca la participación con el TenantId de la fila: el contrato del Tenant Y no
        // tiene ninguna en el Tenant X, y no puede tenerla, porque la participación lleva TenantId en su FK al contrato.
        (await Insertar(_lugarY, _credencialX)).Should().Be(RegistroAccesoConfiguration.FkParticipacion,
            "un contrato del Tenant Y no tiene participaciones en el Tenant X, tampoco sin RLS");
        (await Insertar(_lugarX, _credencialY)).Should().Contain("CredencialesAcceso",
            "la credencial del Tenant Y no casa con TenantId del Tenant X, aunque el Trabajador sea el mismo");
    }

    [Fact]
    public async Task Cada_registro_cita_la_participacion_de_su_Empresa_contratista_y_sin_participacion_no_se_escribe_bajo_runtime()
    {
        Guid otraEmpresa, laQueVuelve, laQueNoHaEmpezado;
        await using (var siembra = Contexto(_tceX.Id))
        {
            var empresa = new Empresa("Otra contratista S.L.", "B10380202");
            var vuelve = new Empresa("Contratista que vuelve S.L.", "B10380210");
            var sinEmpezar = new Empresa("Contratista que no ha empezado S.L.", "B10380228");
            siembra.Empresas.AddRange(empresa, vuelve, sinEmpezar);
            await siembra.SaveChangesAsync();
            (otraEmpresa, laQueVuelve, laQueNoHaEmpezado) = (empresa.Id, vuelve.Id, sinEmpezar.Id);
        }

        var contrato = _lugarX.ContratoAccesoId;
        var hoy = DiaDeNegocio.Hoy();
        await using var propietario = await AbrirPropietarioAsync();
        await using var runtime = Contexto(_tceX.Id, _usuarioX);

        async Task<Guid> Participacion(string estado, DateOnly alta, Guid? empresa = null)
        {
            var id = Guid.NewGuid();
            await using var orden = new NpgsqlCommand(
                """
                INSERT INTO "ParticipacionesContratoAcceso" ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId",
                    "EmpresaContratistaId", "Estado", "FechaAlta", "FechaRetirada", "RetiradaPorUsuarioId", "RetiradaEnUtc",
                    "Version", "CreadoEnUtc", "EstaEliminado")
                SELECT @id, c."TenantId", c."Id", c."ClienteEmpresarialId", @empresa, @estado, @alta,
                       CASE WHEN @estado = 'Retirada' THEN @alta END, CASE WHEN @estado <> 'Activa' THEN @usuario END,
                       CASE WHEN @estado <> 'Activa' THEN now() END, @version, now(), false
                  FROM "ContratosAcceso" c WHERE c."Id" = @contrato;
                """, propietario);
            orden.Parameters.AddWithValue("id", id);
            orden.Parameters.AddWithValue("empresa", empresa ?? otraEmpresa);
            orden.Parameters.AddWithValue("estado", estado);
            orden.Parameters.AddWithValue("alta", alta);
            orden.Parameters.AddWithValue("usuario", _usuarioX);
            orden.Parameters.AddWithValue("version", Guid.NewGuid());
            orden.Parameters.AddWithValue("contrato", contrato);
            (await orden.ExecuteNonQueryAsync()).Should().Be(1);
            return id;
        }

        // Bajo cae_app_runtime y sin pasar por el dominio: lo que decide es la base.
        Task<int> Insertar(Guid empresa, Guid? participacion, Guid clave, DateTime? ocurrido = null) => runtime.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "RegistrosAcceso"
                ("Id", "TenantId", "CentroId", "ContratoAccesoId", "EmpresaContratistaId", "ParticipacionContratoAccesoId",
                 "CredencialId", "TenantOrigenId", "TrabajadorOrigenId", "SujetoNombre", "Tipo", "Medio", "VeredictoAlRegistrar",
                 "OcurridoEnUtc", "RegistradoEnUtc", "RegistradoPorUsuarioId", "ClaveIdempotencia")
            VALUES ({Guid.NewGuid()}, {_tceX.Id}, {_lugarX.CentroId}, {contrato}, {empresa}, {participacion}::uuid,
                    {_credencialX}, {_tecT.Id}, {_trabajador}, 'Ana', 'Entrada', 'PorteriaWeb', 'Autorizado',
                    COALESCE({ocurrido}::timestamptz, now()), now(), {_usuarioX}, {clave});
            """);

        async Task RechazaAsync(Guid empresa, Guid? participacion, string porque)
        {
            var fallo = (await FluentActions.Awaiting(() => Insertar(empresa, participacion, Guid.NewGuid()))
                .Should().ThrowAsync<PostgresException>(porque)).Which;
            fallo.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation, porque);
            fallo.ConstraintName.Should().Be(RegistroAccesoConfiguration.FkParticipacion, porque);
        }

        async Task<Guid?> CitadaAsync(Guid clave)
        {
            await using var orden = new NpgsqlCommand(
                """SELECT "ParticipacionContratoAccesoId" FROM "RegistrosAcceso" WHERE "ClaveIdempotencia" = @clave;""", propietario);
            orden.Parameters.AddWithValue("clave", clave);
            return await orden.ExecuteScalarAsync() as Guid?;
        }

        Guid deSuEmpresa;
        await using (var orden = new NpgsqlCommand(
                         """
                         SELECT "Id" FROM "ParticipacionesContratoAcceso"
                          WHERE "ContratoAccesoId" = @contrato AND "EmpresaContratistaId" = @empresa;
                         """, propietario))
        {
            orden.Parameters.AddWithValue("contrato", contrato);
            orden.Parameters.AddWithValue("empresa", _lugarX.EmpresaContratistaId);
            deSuEmpresa = (Guid)(await orden.ExecuteScalarAsync())!;
        }

        var clave = Guid.NewGuid();
        await RegistrarAsync(_tceX, _usuarioX, _lugarX, _credencialX, clave);
        (await CitadaAsync(clave)).Should().Be(deSuEmpresa, "sin participación en el lugar, la pone la base");

        // IN-44, parte 2c2: la que escribe el dominio (la vigente que dio la aptitud) se guarda tal cual.
        clave = Guid.NewGuid();
        await RegistrarAsync(_tceX, _usuarioX, _lugarX with { ParticipacionContratoAccesoId = deSuEmpresa }, _credencialX, clave);
        (await CitadaAsync(clave)).Should().Be(deSuEmpresa);

        await RechazaAsync(otraEmpresa, null, "una Empresa contratista que no participa en el contrato no registra");

        // Por el repositorio: el rechazo sube como error de dominio (parte 2c2), con el de la base dentro, y el lote no queda en
        // el contexto para el siguiente guardado.
        await using (var circuito = Contexto(_tceX.Id, _usuarioX))
        {
            var repositorio = new RegistroAccesoRepository(circuito);
            var ahora = DateTime.UtcNow;
            repositorio.Agregar(RegistroAcceso.Registrar(
                TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
                new RegistroAcceso.LugarRegistroAcceso(_lugarX.CentroId, contrato, otraEmpresa),
                new RegistroAcceso.Sujeto(_credencialX, _tecT.Id, _trabajador, "Ana Pérez"),
                VeredictoRegistroAcceso.Autorizado, ahora, ahora, _usuarioX, null, Guid.NewGuid()));
            (await FluentActions.Awaiting(() => repositorio.GuardarAsync()).Should().ThrowAsync<RegistroSinParticipacionException>())
                .Which.InnerException.Should().BeOfType<DbUpdateException>()
                .Which.InnerException.Should().BeOfType<PostgresException>()
                .Which.ConstraintName.Should().Be(RegistroAccesoConfiguration.FkParticipacion);
            circuito.ChangeTracker.Entries().Should().NotContain(e => e.State == EntityState.Added,
                "el registro rechazado no se reintenta en el siguiente guardado del circuito");
        }

        var anulada = await Participacion("Anulada", hoy.AddDays(-6));
        await RechazaAsync(otraEmpresa, null, "una participación anulada no estuvo ningún día");
        await RechazaAsync(otraEmpresa, anulada, "tampoco si la fila la cita a mano");

        var retirada = await Participacion("Retirada", hoy.AddDays(-1));
        clave = Guid.NewGuid();
        (await Insertar(otraEmpresa, null, clave)).Should().Be(1);
        (await CitadaAsync(clave)).Should().Be(retirada, "la salida de quien ya no está autorizado se registra (D-4)");

        var activa = await Participacion("Activa", hoy.AddDays(-3));
        clave = Guid.NewGuid();
        (await Insertar(otraEmpresa, null, clave)).Should().Be(1, "la FK ya no exige la Empresa contratista de la columna de compatibilidad");
        (await CitadaAsync(clave)).Should().Be(activa, "la activa va antes que una retirada con alta más reciente");

        clave = Guid.NewGuid();
        (await Insertar(otraEmpresa, retirada, clave)).Should().Be(1);
        (await CitadaAsync(clave)).Should().Be(retirada, "una participación escrita y coherente se respeta");

        await RechazaAsync(otraEmpresa, deSuEmpresa, "la participación citada tiene que ser de esa Empresa contratista");
        await RechazaAsync(_lugarX.EmpresaContratistaId, activa, "y al revés");

        // IN-44, parte 2c2, por EF: la participación que escribe el dominio llega a la base. Con null el disparador habría
        // elegido la activa, así que citar la retirada distingue «EF envía el valor» de «lo rellenó la base».
        var deOtraEmpresa = new RegistroAcceso.LugarRegistroAcceso(_lugarX.CentroId, contrato, otraEmpresa, retirada);
        clave = Guid.NewGuid();
        await RegistrarAsync(_tceX, _usuarioX, deOtraEmpresa, _credencialX, clave);
        (await CitadaAsync(clave)).Should().Be(retirada, "la escrita por el dominio se guarda tal cual");

        // Y la escrita por el dominio que la base no admite (anulada) sube también como error de dominio.
        await using (var circuito = Contexto(_tceX.Id, _usuarioX))
        {
            var repositorio = new RegistroAccesoRepository(circuito);
            var ahora = DateTime.UtcNow;
            repositorio.Agregar(RegistroAcceso.Registrar(
                TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, deOtraEmpresa with { ParticipacionContratoAccesoId = anulada },
                new RegistroAcceso.Sujeto(_credencialX, _tecT.Id, _trabajador, "Ana Pérez"),
                VeredictoRegistroAcceso.Autorizado, ahora, ahora, _usuarioX, null, Guid.NewGuid()));
            await FluentActions.Awaiting(() => repositorio.GuardarAsync()).Should().ThrowAsync<RegistroSinParticipacionException>();
        }

        // El día de negocio del registro decide antes que el estado: una activa con alta futura todavía se puede anular,
        // y la fila no se corrige. Las 23:30 UTC de la víspera del alta son ya el día del alta en Europe/Madrid.
        var salio = await Participacion("Retirada", hoy.AddDays(-5), laQueVuelve);
        var volvera = await Participacion("Activa", hoy.AddDays(5), laQueVuelve);
        clave = Guid.NewGuid();
        (await Insertar(laQueVuelve, null, clave)).Should().Be(1);
        (await CitadaAsync(clave)).Should().Be(salio, "la activa que aún no ha empezado no ampara un registro de hoy");
        clave = Guid.NewGuid();
        (await Insertar(laQueVuelve, null, clave, hoy.AddDays(4).ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc))).Should().Be(1);
        (await CitadaAsync(clave)).Should().Be(salio, "el mediodía de la víspera sigue siendo la víspera");
        clave = Guid.NewGuid();
        (await Insertar(laQueVuelve, null, clave, hoy.AddDays(4).ToDateTime(new TimeOnly(23, 30), DateTimeKind.Utc))).Should().Be(1);
        (await CitadaAsync(clave)).Should().Be(volvera, "el día se cuenta en Europe/Madrid, no en UTC");

        // Si ninguna había empezado el día del registro, la activa no eliminada va antes que una retirada de alta más reciente.
        var retiradaFutura = await Participacion("Retirada", hoy.AddDays(3), laQueNoHaEmpezado);
        var activaFutura = await Participacion("Activa", hoy.AddDays(2), laQueNoHaEmpezado);
        clave = Guid.NewGuid();
        (await Insertar(laQueNoHaEmpezado, null, clave)).Should().Be(1);
        (await CitadaAsync(clave)).Should().Be(activaFutura, "sin ninguna empezada, primero la activa no eliminada");

        // Una activa eliminada no va delante: entonces decide el alta más reciente.
        await using (var eliminar = new NpgsqlCommand(
                         """UPDATE "ParticipacionesContratoAcceso" SET "EstaEliminado" = true WHERE "Id" = @id;""", propietario))
        {
            eliminar.Parameters.AddWithValue("id", activaFutura);
            (await eliminar.ExecuteNonQueryAsync()).Should().Be(1);
        }
        clave = Guid.NewGuid();
        (await Insertar(laQueNoHaEmpezado, null, clave)).Should().Be(1);
        (await CitadaAsync(clave)).Should().Be(retiradaFutura, "la activa eliminada no cuenta como activa: gana el alta más reciente");

        // Y entre las que ya habían empezado y ya salieron, también el alta más reciente, por delante de las que no han empezado.
        await Participacion("Retirada", hoy.AddDays(-9), laQueNoHaEmpezado);
        var ultimaQueSalio = await Participacion("Retirada", hoy.AddDays(-8), laQueNoHaEmpezado);
        clave = Guid.NewGuid();
        (await Insertar(laQueNoHaEmpezado, null, clave)).Should().Be(1);
        (await CitadaAsync(clave)).Should().Be(ultimaQueSalio, "de dos retiradas ya empezadas, la de alta más reciente");

        // Sin SECURITY DEFINER: lee las participaciones con la RLS de quien inserta.
        await using var funcion = new NpgsqlCommand(
            """
            SELECT p.prosecdef, array_to_string(p.proconfig, ',')
              FROM pg_proc p WHERE p.oid = 'public.registro_acceso_participacion()'::regprocedure;
            """, propietario);
        await using var lector = await funcion.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeFalse("SECURITY INVOKER");
        lector.GetString(1).Should().Contain("search_path=pg_catalog, pg_temp");
        await lector.CloseAsync();

        // Con el disparador apagado, la FK no comprueba una fila sin participación (MATCH SIMPLE): la para el CHECK.
        await using (var apagar = new NpgsqlCommand(
                         """ALTER TABLE "RegistrosAcceso" DISABLE TRIGGER "TR_RegistrosAcceso_Participacion";""", propietario))
            await apagar.ExecuteNonQueryAsync();
        var sinDisparador = (await FluentActions.Awaiting(() => Insertar(otraEmpresa, null, Guid.NewGuid()))
            .Should().ThrowAsync<PostgresException>()).Which;
        sinDisparador.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        sinDisparador.ConstraintName.Should().Be("CK_RegistrosAcceso_ConParticipacion");
    }

    private async Task<(RegistroAcceso.LugarRegistroAcceso Lugar, Guid Credencial)> SembrarAsync(Tenant tce, Guid usuario)
    {
        RegistroAcceso.LugarRegistroAcceso lugar;
        await using (var contexto = Contexto(tce.Id))
        {
            var cliente = Empresa.CrearComoCliente($"Cliente empresarial de {tce.Nombre}", "B10380186", false, null, null);
            var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
            contexto.Empresas.AddRange(cliente, contratista);
            var centro = new Centro(cliente.Id, cliente.Id, "Nave logística norte");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
            lugar = new RegistroAcceso.LugarRegistroAcceso(centro.Id, contrato.Id, contratista.Id);
        }

        await using (var contexto = Contexto(tce.Id, usuario))
        {
            var credencial = CredencialAcceso.Emitir(
                new CredencialAcceso.Sujeto(_tecT.Id, _trabajador, "Ana Pérez", "12345678Z"), usuario, DateTime.UtcNow, serieAnterior: null);
            contexto.CredencialesAcceso.Add(credencial);
            await contexto.SaveChangesAsync();
            return (lugar, credencial.Id);
        }
    }

    private async Task<Guid> RegistrarAsync(Tenant tce, Guid usuario, RegistroAcceso.LugarRegistroAcceso lugar, Guid credencial, Guid? clave = null)
    {
        await using var contexto = Contexto(tce.Id, usuario);
        var ahora = DateTime.UtcNow;
        var registro = RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, lugar,
            new RegistroAcceso.Sujeto(credencial, _tecT.Id, _trabajador, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, ahora, ahora, usuario, null, clave ?? Guid.NewGuid());
        contexto.RegistrosAcceso.Add(registro);
        await contexto.SaveChangesAsync();
        return registro.Id;
    }

    private async Task<NpgsqlConnection> AbrirPropietarioAsync()
    {
        var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        return conexion;
    }

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra y lectura de control). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
