using CaeManager.Application.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Configuracion;

/// <summary>
/// Configuración de Inbound del Tenant TCE (IN-40a) bajo <c>cae_app_runtime</c> con contexto firmado. X e Y son dos Tenants
/// TCE. Lo que prueba la base: las dos tablas tienen RLS forzada con la política de aislamiento; cada Tenant ve solo su
/// configuración y su historial; el runtime da de alta y cambia solo los ajustes y la versión de la configuración, nunca la
/// borra ni reasigna el Tenant; el historial solo se inserta (sin UPDATE ni DELETE); Soporte y aprovisionamiento no tocan
/// ninguna de las dos; y los CHECK rechazan un historial que no encadena versiones o lleva un valor ajeno a su ajuste.
/// </summary>
public partial class ConfiguracionInboundTenantBajoRuntimeTests : IAsyncLifetime
{
    private const string Configuraciones = "ConfiguracionesInboundTenant";
    private const string Cambios = "CambiosConfiguracionInbound";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tceX.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tceX, _tceY);
        var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.Administrador]);
        Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.Administrador]);
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Theory]
    [InlineData(Configuraciones)]
    [InlineData(Cambios)]
    public async Task Las_dos_tablas_tienen_RLS_forzada_con_la_politica_de_aislamiento(string tabla)
    {
        await using var propietario = await AbrirComoPropietarioAsync();
        await using var orden = new NpgsqlCommand(
            $"""
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   (SELECT array_agg(p.polname::text ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = 'public."{tabla}"'::regclass;
            """, propietario);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeTrue("ENABLE ROW LEVEL SECURITY");
        lector.GetBoolean(1).Should().BeTrue("FORCE ROW LEVEL SECURITY");
        lector.GetFieldValue<string[]>(2).Should().Equal("aislamiento_tenant");
    }

    [Fact]
    public async Task El_runtime_cambia_solo_ajustes_y_version_de_la_configuracion_y_el_historial_solo_se_inserta()
    {
        await using var propietario = await AbrirComoPropietarioAsync();

        (await TablaAsync(propietario, "cae_app_runtime", Configuraciones, "SELECT")).Should().BeTrue();
        (await TablaAsync(propietario, "cae_app_runtime", Configuraciones, "INSERT")).Should().BeTrue();
        (await TablaAsync(propietario, "cae_app_runtime", Configuraciones, "DELETE")).Should().BeFalse("la configuración se cambia, no se borra");
        (await TablaAsync(propietario, "cae_app_runtime", Configuraciones, "TRUNCATE")).Should().BeFalse();
        var editables = new[]
        {
            "ModoDocumentoCaducado", "ModoContratoFinalizado", "ModoNuevaVersionInformacionCentro", "ModoAltaDeSujeto",
            "ModoAccidenteOParalizacion", "ModoPermisoDeTrabajoAbierto", "ModoCambioDeActividadOCentro",
            "ModoRequisitoQueBloqueaPagoIncumplido", "ModoSlaDeValidacionRoto", "ModoCierreDelDia", "AltaPorCif",
            "AltaSubcontratacion", "PlazoRegistrosAccesoDias", "NumeroVersion", "Version",
        };
        foreach (var columna in editables)
            (await ColumnaAsync(propietario, "cae_app_runtime", Configuraciones, columna)).Should().BeTrue(columna);
        foreach (var columna in new[] { "Id", "TenantId", "CreadoEnUtc", "EstaEliminado", "EliminadoEnUtc", "EliminadoPorUsuarioId" })
            (await ColumnaAsync(propietario, "cae_app_runtime", Configuraciones, columna)).Should().BeFalse($"{columna}: ni el Tenant ni la identidad se reescriben");

        (await TablaAsync(propietario, "cae_app_runtime", Cambios, "SELECT")).Should().BeTrue();
        (await TablaAsync(propietario, "cae_app_runtime", Cambios, "INSERT")).Should().BeTrue();
        foreach (var privilegio in new[] { "UPDATE", "DELETE", "TRUNCATE" })
            (await TablaAsync(propietario, "cae_app_runtime", Cambios, privilegio)).Should().BeFalse($"el historial solo se inserta: {privilegio}");

        foreach (var tabla in new[] { Configuraciones, Cambios })
            foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
                foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
                    (await TablaAsync(propietario, rol, tabla, privilegio)).Should().BeFalse($"{rol}: {privilegio} en {tabla}");
    }

    [Fact]
    public async Task Bajo_runtime_el_historial_no_se_edita_ni_se_borra_y_la_configuracion_no_se_borra_ni_cambia_de_Tenant()
    {
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.SoloProponer, _usuarioX, DateTime.UtcNow));

        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        foreach (var sentencia in new[]
                 {
                     $"UPDATE \"{Cambios}\" SET \"ValorNuevo\" = 'Activa'",
                     $"DELETE FROM \"{Cambios}\"",
                     $"DELETE FROM \"{Configuraciones}\"",
                     $"UPDATE \"{Configuraciones}\" SET \"TenantId\" = gen_random_uuid()",
                 })
        {
            (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(sentencia)).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sentencia);
        }
    }

    [Fact]
    public async Task La_revalidacion_se_guarda_por_Cliente_empresarial_y_el_otro_Tenant_no_lee_la_eleccion()
    {
        var uno = Empresa.CrearComoCliente("Primera", "B10380186", false, null, null);
        var otro = Empresa.CrearComoCliente("Segunda", "B10380194", false, null, null);
        await using (var siembra = Contexto(_tceX.Id))
        {
            siembra.Empresas.AddRange(uno, otro);
            await siembra.SaveChangesAsync();
        }

        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarRevalidacionIdentidad(uno.Id, true, _usuarioX, DateTime.UtcNow));
        await using (var propio = Contexto(_tceX.Id, _usuarioX))
        {
            var configuracion = await propio.ConfiguracionesInboundTenant.SingleAsync();
            configuracion.RevalidaAlCambiarIdentidad(uno.Id).Should().BeTrue();
            configuracion.RevalidaAlCambiarIdentidad(otro.Id).Should().BeFalse();
            (await propio.CambiosConfiguracionInbound.SingleAsync()).ClienteEmpresarialDelAjusteId.Should().Be(uno.Id);
        }

        await using var ajeno = Contexto(_tceY.Id, _usuarioY);
        (await ajeno.ConfiguracionesInboundTenant.AnyAsync()).Should().BeFalse();
        (await ajeno.CambiosConfiguracionInbound.AnyAsync()).Should().BeFalse();
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarRevalidacionIdentidad(uno.Id, false, _usuarioX, DateTime.UtcNow));
        await using var releido = Contexto(_tceX.Id, _usuarioX);
        (await releido.ConfiguracionesInboundTenant.SingleAsync()).RevalidaAlCambiarIdentidad(uno.Id).Should().BeFalse();
        (await releido.CambiosConfiguracionInbound.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task La_modalidad_de_subcontratacion_se_guarda_por_Tenant_TCE_con_historial_propio()
    {
        await GuardarCambioAsync(_tceX.Id, _usuarioX,
            c => c.CambiarAltaSubcontratacion(ModoAltaSubcontratacion.Directa, _usuarioX, DateTime.UtcNow));
        await GuardarCambioAsync(_tceY.Id, _usuarioY,
            c => c.CambiarAltaPorCif(ModoAltaPorCif.Automatica, _usuarioY, DateTime.UtcNow));
        await using var otro = Contexto(_tceY.Id, _usuarioY);
        (await otro.ConfiguracionesInboundTenant.IgnoreQueryFilters().SingleAsync()).AltaSubcontratacion
            .Should().Be(ModoAltaSubcontratacion.RequiereConfirmacion);
        await GuardarCambioAsync(_tceX.Id, _usuarioX,
            c => c.CambiarAltaSubcontratacion(ModoAltaSubcontratacion.RequiereConfirmacion, _usuarioX, DateTime.UtcNow));
        await using var db = Contexto(_tceX.Id, _usuarioX);
        (await db.CambiosConfiguracionInbound.IgnoreQueryFilters().OrderBy(c => c.VersionNueva)
            .Select(c => c.ValorNuevo).ToListAsync()).Should().Equal("Directa", "RequiereConfirmacion");
        (await db.ConfiguracionesInboundTenant.SingleAsync()).AltaSubcontratacion
            .Should().Be(ModoAltaSubcontratacion.RequiereConfirmacion);
    }

    [Fact]
    public async Task Cada_cambio_guardado_sube_la_version_y_deja_su_fila_de_historial()
    {
        var id = await GuardarCambioAsync(_tceX.Id, _usuarioX,
            c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.SoloProponer, _usuarioX, DateTime.UtcNow));
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarAltaPorCif(ModoAltaPorCif.Automatica, _usuarioX, DateTime.UtcNow));
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.SoloProponer, _usuarioX, DateTime.UtcNow));

        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var configuracion = await contexto.ConfiguracionesInboundTenant.SingleAsync();
        configuracion.Id.Should().Be(id);
        configuracion.NumeroVersion.Should().Be(2, "el tercer cambio repetía el valor y no cuenta");
        configuracion.ModoDocumentoCaducado.Should().Be(ModoCadena.SoloProponer);
        configuracion.AltaPorCif.Should().Be(ModoAltaPorCif.Automatica);
        (await contexto.CambiosConfiguracionInbound.OrderBy(h => h.VersionNueva)
                .Select(h => new { h.ConfiguracionInboundTenantId, h.VersionAnterior, h.VersionNueva, h.Ajuste, h.ValorAnterior, h.ValorNuevo, h.CambiadoPorUsuarioId })
                .ToListAsync())
            .Should().Equal(
                new { ConfiguracionInboundTenantId = id, VersionAnterior = 0, VersionNueva = 1, Ajuste = "C-1", ValorAnterior = "Apagada", ValorNuevo = "SoloProponer", CambiadoPorUsuarioId = _usuarioX },
                new { ConfiguracionInboundTenantId = id, VersionAnterior = 1, VersionNueva = 2, Ajuste = "AltaPorCif", ValorAnterior = "ConAceptacion", ValorNuevo = "Automatica", CambiadoPorUsuarioId = _usuarioX });
    }

    [Fact]
    public async Task Dos_Tenants_TCE_ven_cada_uno_su_configuracion_y_su_historial_y_el_otro_ve_cero_filas()
    {
        var deX = await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.CierreDelDia, ModoCadena.Activa, _usuarioX, DateTime.UtcNow));

        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            (await contexto.ConfiguracionesInboundTenant.IgnoreQueryFilters().CountAsync()).Should().Be(0, "RLS, sin el filtro de EF");
            (await contexto.CambiosConfiguracionInbound.IgnoreQueryFilters().CountAsync()).Should().Be(0, "RLS, sin el filtro de EF");
            (await contexto.Database.ExecuteSqlRawAsync(
                    "UPDATE \"ConfiguracionesInboundTenant\" SET \"ModoCierreDelDia\" = 'Apagada' WHERE \"Id\" = {0}", deX))
                .Should().Be(0, "la RLS no deja al Tenant Y tocar la configuración del X");
        }

        var deY = await GuardarCambioAsync(_tceY.Id, _usuarioY, c => c.CambiarAltaPorCif(ModoAltaPorCif.Automatica, _usuarioY, DateTime.UtcNow));

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.ConfiguracionesInboundTenant.IgnoreQueryFilters().Select(c => c.Id).ToListAsync()).Should().Equal(deX);
            (await contexto.CambiosConfiguracionInbound.IgnoreQueryFilters().Select(h => h.Ajuste).ToListAsync()).Should().Equal("C-10");
        }

        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            (await contexto.ConfiguracionesInboundTenant.IgnoreQueryFilters().Select(c => c.Id).ToListAsync()).Should().Equal(deY);
            (await contexto.CambiosConfiguracionInbound.IgnoreQueryFilters().Select(h => h.Ajuste).ToListAsync()).Should().Equal("AltaPorCif");
        }
    }

    [Fact]
    public async Task Un_historial_del_Tenant_Y_no_puede_colgar_de_la_configuracion_del_X()
    {
        var deX = await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, DateTime.UtcNow));

        await using var contexto = Contexto(_tceY.Id, _usuarioY);
        var insercion = () => contexto.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "CambiosConfiguracionInbound" ("Id", "TenantId", "ConfiguracionInboundTenantId", "VersionAnterior", "VersionNueva", "Ajuste",
                "ValorAnterior", "ValorNuevo", "CambiadoPorUsuarioId", "CambiadoEnUtc")
            VALUES (gen_random_uuid(), {0}, {1}, 1, 2, 'C-1', 'Activa', 'Apagada', {2}, now())
            """, _tceY.Id, deX, _usuarioY);

        (await insercion.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation, "la FK compuesta lleva el TenantId");
    }

    [Fact]
    public async Task Una_segunda_configuracion_en_el_mismo_Tenant_choca_con_el_indice_unico()
    {
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, DateTime.UtcNow));

        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var segunda = ConfiguracionInboundTenant.PorOmision();
        segunda.CambiarAltaPorCif(ModoAltaPorCif.Automatica, _usuarioX, DateTime.UtcNow);
        contexto.ConfiguracionesInboundTenant.Add(segunda);

        (await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlazoRegistrosAcceso_no_pierde_el_historial_al_revertir_incluso_si_se_retiro_el_plazo(bool conHistorial)
    {
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarAltaPorCif(ModoAltaPorCif.Automatica, _usuarioX, DateTime.UtcNow));
        if (conHistorial)
        {
            await GuardarCambioAsync(_tceY.Id, _usuarioY, c => c.CambiarPlazoRegistrosAcceso(90, _usuarioY, DateTime.UtcNow));
            await GuardarCambioAsync(_tceY.Id, _usuarioY, c => c.CambiarPlazoRegistrosAcceso(null, _usuarioY, DateTime.UtcNow));
        }
        await using var contexto = Contexto(_tceX.Id);
        var ensamblado = contexto.GetService<IMigrationsAssembly>();
        var migracion = ensamblado.CreateMigration(ensamblado.Migrations.Single(m =>
            m.Key.EndsWith("_PlazoRegistrosAccesoInbound", StringComparison.Ordinal)).Value, contexto.Database.ProviderName!);
        var comandos = contexto.GetService<IMigrationsSqlGenerator>().Generate(migracion.DownOperations);
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var tx = await conexion.BeginTransactionAsync();
        await using var orden = new NpgsqlCommand(string.Join("\n", comandos.Select(c => c.CommandText)), conexion, tx);
        if (conHistorial)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => orden.ExecuteNonQueryAsync());
            error.SqlState.Should().Be("23514");
        }
        else
        {
            await orden.ExecuteNonQueryAsync();
            orden.CommandText = """
                SELECT NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = 'public."ConfiguracionesInboundTenant"'::regclass
                    AND attname = 'PlazoRegistrosAccesoDias' AND NOT attisdropped)
                    AND (SELECT relforcerowsecurity FROM pg_class WHERE oid = 'public."ConfiguracionesInboundTenant"'::regclass)
                    AND (SELECT relforcerowsecurity FROM pg_class WHERE oid = 'public."CambiosConfiguracionInbound"'::regclass)
                """;
            (await orden.ExecuteScalarAsync()).Should().Be(true);
        }
        await tx.RollbackAsync();
        await using var otro = Contexto(_tceY.Id, _usuarioY);
        (await otro.CambiosConfiguracionInbound.CountAsync()).Should().Be(conHistorial ? 2 : 0);
    }

    [Fact]
    public async Task Plazo_de_registros_de_acceso_se_guarda_solo_para_el_Tenant_TCE_y_conserva_su_historial()
    {
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarPlazoRegistrosAcceso(90, _usuarioX, DateTime.UtcNow));
        await GuardarCambioAsync(_tceY.Id, _usuarioY, c => c.CambiarAltaPorCif(ModoAltaPorCif.Automatica, _usuarioY, DateTime.UtcNow));
        await using var otro = Contexto(_tceY.Id, _usuarioY);
        (await otro.ConfiguracionesInboundTenant.IgnoreQueryFilters().SingleAsync()).PlazoRegistrosAccesoDias.Should().BeNull();
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarPlazoRegistrosAcceso(60, _usuarioX, DateTime.UtcNow));
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarPlazoRegistrosAcceso(null, _usuarioX, DateTime.UtcNow));
        await using var db = Contexto(_tceX.Id, _usuarioX);
        (await db.ConfiguracionesInboundTenant.SingleAsync()).PlazoRegistrosAccesoDias.Should().BeNull();
        (await db.CambiosConfiguracionInbound.IgnoreQueryFilters().OrderBy(c => c.VersionNueva)
            .Select(c => c.ValorNuevo).ToListAsync()).Should().Equal("90", "60", "SinConfigurar");
    }

    [Theory]
    [InlineData(1, 2, "PlazoRegistrosAccesoDias", "SinConfigurar", "0", "CK_CambiosConfiguracionInbound_ValoresDelAjuste")]
    [InlineData(1, 2, "PlazoRegistrosAccesoDias", "2147483648", "90", "CK_CambiosConfiguracionInbound_ValoresDelAjuste")]
    [InlineData(1, 1, "C-1", "Apagada", "Activa", "CK_CambiosConfiguracionInbound_VersionConsecutiva")]
    [InlineData(1, 3, "C-1", "Apagada", "Activa", "CK_CambiosConfiguracionInbound_VersionConsecutiva")]
    [InlineData(1, 2, "C-1", "Activa", "Activa", "CK_CambiosConfiguracionInbound_CambiaElValor")]
    [InlineData(1, 2, "C-11", "Apagada", "Activa", "CK_CambiosConfiguracionInbound_Ajuste")]
    [InlineData(1, 2, "C-1", "Apagada", "Automatica", "CK_CambiosConfiguracionInbound_ValoresDelAjuste")]
    [InlineData(1, 2, "AltaSubcontratacion", "RequiereConfirmacion", "Automatica", "CK_CambiosConfiguracionInbound_ValoresDelAjuste")]
    [InlineData(1, 2, "AltaPorCif", "ConAceptacion", "Activa", "CK_CambiosConfiguracionInbound_ValoresDelAjuste")]
    public async Task Los_CHECK_rechazan_un_historial_incoherente_aunque_se_salte_el_dominio(
        int versionAnterior, int versionNueva, string ajuste, string valorAnterior, string valorNuevo, string restriccion)
    {
        var deX = await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, DateTime.UtcNow));

        await using var propietario = await AbrirComoPropietarioAsync();
        await using var orden = new NpgsqlCommand(
            $"""
            INSERT INTO "{Cambios}" ("Id", "TenantId", "ConfiguracionInboundTenantId", "VersionAnterior", "VersionNueva", "Ajuste",
                "ValorAnterior", "ValorNuevo", "CambiadoPorUsuarioId", "CambiadoEnUtc")
            VALUES (gen_random_uuid(), @tenant, @configuracion, @anterior, @nueva, @ajuste, @valorAnterior, @valorNuevo, gen_random_uuid(), now());
            """, propietario);
        orden.Parameters.AddWithValue("tenant", _tceX.Id);
        orden.Parameters.AddWithValue("configuracion", deX);
        orden.Parameters.AddWithValue("anterior", versionAnterior);
        orden.Parameters.AddWithValue("nueva", versionNueva);
        orden.Parameters.AddWithValue("ajuste", ajuste);
        orden.Parameters.AddWithValue("valorAnterior", valorAnterior);
        orden.Parameters.AddWithValue("valorNuevo", valorNuevo);

        var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        fallo.Which.ConstraintName.Should().Be(restriccion);
    }

    [Fact]
    public async Task Una_version_nueva_repetida_choca_con_el_indice_unico_del_historial()
    {
        var deX = await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, DateTime.UtcNow));

        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var repetida = () => contexto.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "CambiosConfiguracionInbound" ("Id", "TenantId", "ConfiguracionInboundTenantId", "VersionAnterior", "VersionNueva", "Ajuste",
                "ValorAnterior", "ValorNuevo", "CambiadoPorUsuarioId", "CambiadoEnUtc")
            VALUES (gen_random_uuid(), {0}, {1}, 0, 1, 'C-2', 'Apagada', 'Activa', {2}, now())
            """, _tceX.Id, deX, _usuarioX);

        (await repetida.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task Dos_editores_sobre_la_misma_version_el_segundo_no_se_guarda_y_no_deja_historial()
    {
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, DateTime.UtcNow));

        await using var primero = Contexto(_tceX.Id, _usuarioX);
        await using var segundo = Contexto(_tceX.Id, _usuarioX);
        var dePrimero = await primero.ConfiguracionesInboundTenant.SingleAsync();
        var deSegundo = await segundo.ConfiguracionesInboundTenant.SingleAsync();

        dePrimero.CambiarModo(CadenaInbound.ContratoFinalizado, ModoCadena.SoloProponer, _usuarioX, DateTime.UtcNow);
        await primero.SaveChangesAsync();
        deSegundo.CambiarAltaPorCif(ModoAltaPorCif.Automatica, _usuarioX, DateTime.UtcNow);

        // Lo para el token de concurrencia (DbUpdateConcurrencyException) o, si EF manda antes la fila del historial, el
        // índice único de la versión nueva (23505): las dos son DbUpdateException y ninguna deja nada guardado.
        var error = await FluentActions.Awaiting(() => segundo.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
        (error.Which is DbUpdateConcurrencyException || error.Which.InnerException is PostgresException { SqlState: "23505" })
            .Should().BeTrue(error.Which.ToString());

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        (await lectura.ConfiguracionesInboundTenant.Select(c => c.NumeroVersion).SingleAsync()).Should().Be(2);
        (await lectura.CambiosConfiguracionInbound.Select(h => h.Ajuste).OrderBy(a => a).ToListAsync())
            .Should().Equal("C-1", "C-2");
    }

    [Fact]
    public async Task El_repositorio_relee_la_configuracion_que_el_circuito_ya_tenia_rastreada_tras_el_cambio_de_otra_persona()
    {
        // El contexto de un circuito de Blazor Server: guarda una vez y sigue vivo con la configuración rastreada (IN-40b).
        await using var circuito = Contexto(_tceX.Id, _usuarioX);
        var repositorio = new CaeManager.Infrastructure.Inbound.Persistence.ConfiguracionInboundTenantRepository(circuito);
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, DateTime.UtcNow);
        repositorio.Agregar(configuracion);
        await circuito.SaveChangesAsync();

        // Otra persona, desde otro circuito, la sube a la versión 2.
        await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.ContratoFinalizado, ModoCadena.SoloProponer, _usuarioX, DateTime.UtcNow));

        // El primer circuito relee la versión 2 (no la 1 rastreada) y su cambio sobre ella se guarda sin conflicto.
        var releida = await repositorio.ObtenerAsync();
        releida!.NumeroVersion.Should().Be(2, "sin la relectura, el comando compararía la versión de pantalla con la rastreada");
        releida.CambiarAltaPorCif(ModoAltaPorCif.Automatica, _usuarioX, DateTime.UtcNow);
        await circuito.SaveChangesAsync();

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        (await lectura.ConfiguracionesInboundTenant.Select(c => c.NumeroVersion).SingleAsync()).Should().Be(3);
    }

    [Fact]
    public async Task Borrar_la_configuracion_con_la_identidad_propietaria_borra_su_historial_en_cascada()
    {
        var deX = await GuardarCambioAsync(_tceX.Id, _usuarioX, c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, DateTime.UtcNow));
        var deY = await GuardarCambioAsync(_tceY.Id, _usuarioY, c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioY, DateTime.UtcNow));

        // Lo que hace RetiradaTenantDemoService con la identidad de bootstrap: quitar las filas del Tenant retirado.
        await using (var contexto = Contexto(_tceX.Id))
        {
            var configuracion = await contexto.ConfiguracionesInboundTenant.IgnoreQueryFilters().SingleAsync(c => c.Id == deX);
            contexto.ConfiguracionesInboundTenant.Remove(configuracion);
            await contexto.SaveChangesAsync();
        }

        await using var propietario = await AbrirComoPropietarioAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT count(*) FILTER (WHERE "ConfiguracionInboundTenantId" = @x), count(*) FILTER (WHERE "ConfiguracionInboundTenantId" = @y)
            FROM "CambiosConfiguracionInbound";
            """, propietario);
        orden.Parameters.AddWithValue("x", deX);
        orden.Parameters.AddWithValue("y", deY);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetInt64(0).Should().Be(0, "el historial del Tenant retirado se va con su configuración");
        lector.GetInt64(1).Should().Be(1, "el del otro Tenant no se toca");
    }

    // Carga la configuración del Tenant (o parte de la por omisión), aplica el cambio y guarda.
    private async Task<Guid> GuardarCambioAsync(Guid tenantId, Guid usuario, Action<ConfiguracionInboundTenant> cambio)
    {
        await using var contexto = Contexto(tenantId, usuario);
        var configuracion = await contexto.ConfiguracionesInboundTenant.SingleOrDefaultAsync();
        if (configuracion is null)
        {
            configuracion = ConfiguracionInboundTenant.PorOmision();
            cambio(configuracion);
            contexto.ConfiguracionesInboundTenant.Add(configuracion);
        }
        else
        {
            cambio(configuracion);
        }

        await contexto.SaveChangesAsync();
        return configuracion.Id;
    }

    private async Task<NpgsqlConnection> AbrirComoPropietarioAsync()
    {
        var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        return conexion;
    }

    private static async Task<bool> TablaAsync(NpgsqlConnection conexion, string rol, string tabla, string privilegio)
    {
        await using var orden = new NpgsqlCommand($"SELECT has_table_privilege(@rol, 'public.\"{tabla}\"', @privilegio)", conexion);
        orden.Parameters.AddWithValue("rol", rol);
        orden.Parameters.AddWithValue("privilegio", privilegio);
        return (bool)(await orden.ExecuteScalarAsync())!;
    }

    private static async Task<bool> ColumnaAsync(NpgsqlConnection conexion, string rol, string tabla, string columna)
    {
        await using var orden = new NpgsqlCommand($"SELECT has_column_privilege(@rol, 'public.\"{tabla}\"', @columna, 'UPDATE')", conexion);
        orden.Parameters.AddWithValue("rol", rol);
        orden.Parameters.AddWithValue("columna", columna);
        return (bool)(await orden.ExecuteScalarAsync())!;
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

    // Con usuario o Sistema se usa cae_app_runtime con contexto firmado. La identidad propietaria siembra y verifica.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, bool sistema = false, IActorAuditoria? actor = null,
        Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor? lector = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id
            ? new CurrentUserServiceFalso(id, Roles.Administrador, tenantOrigenId: tenantId)
            : sistema ? new CurrentUserServiceFalso() : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        if (lector is not null)
            opciones.AddInterceptors(lector);
        if (actor is not null)
            opciones.AddInterceptors(new CaeManager.Infrastructure.Auditing.AuditoriaInterceptor(actor));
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
