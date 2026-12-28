using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ControlAcceso.Commands.AsignarCentrosControlAcceso;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerCentrosDeControlAccesoDeUsuario;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ControlAcceso;

/// <summary>
/// AF-01: la tabla <c>UsuariosControlAccesoCentro</c> (los Centros de portería de cada persona con el rol «Control de acceso»)
/// bajo <c>cae_app_runtime</c> con contexto firmado. X e Y son dos Tenants TCE. Lo que prueba la base: RLS habilitada y forzada
/// con la política de aislamiento; el runtime inserta, lee y borra pero no reescribe; Soporte solo lee; un Tenant no ve ni
/// borra las filas de otro y no puede escribir con el Tenant de otro; la clave foránea compuesta impide asignar un Centro de
/// otro Tenant; y no hay dos filas iguales.
/// </summary>
public class UsuariosControlAccesoCentroBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _x = new("Tenant TCE X");
    private readonly Tenant _y = new("Tenant TCE Y");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();
    private readonly Guid _portero = Guid.NewGuid();

    private Guid _centroX1;
    private Guid _centroX2;
    private Guid _centroY;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_x.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_x, _y);
            await contexto.SaveChangesAsync();
        }

        _centroX1 = await CrearCentroAsync(_x.Id, "B10380186", "Planta 1 de X");
        _centroX2 = await CrearCentroAsync(_x.Id, "B10380194", "Planta 2 de X");
        _centroY = await CrearCentroAsync(_y.Id, "B10380186", "Planta de Y");
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    private async Task<Guid> CrearCentroAsync(Guid tenantId, string cif, string nombre)
    {
        await using var contexto = Contexto(tenantId);
        var cliente = Empresa.CrearComoCliente($"Cliente de {nombre}", cif, false, null, null);
        contexto.Empresas.Add(cliente);
        var centro = new Centro(cliente.Id, cliente.Id, nombre);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        return centro.Id;
    }

    [Fact]
    public async Task La_tabla_tiene_RLS_forzada_con_la_politica_de_aislamiento()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   (SELECT array_agg(p.polname::text ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = 'public."UsuariosControlAccesoCentro"'::regclass;
            """, propietario);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeTrue("ENABLE ROW LEVEL SECURITY");
        lector.GetBoolean(1).Should().BeTrue("FORCE ROW LEVEL SECURITY");
        lector.GetFieldValue<string[]>(2).Should().Equal("aislamiento_tenant");
    }

    [Fact]
    public async Task El_runtime_lee_inserta_y_borra_pero_no_reescribe_y_Soporte_solo_lee()
    {
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();

        async Task<bool> Tabla(string rol, string privilegio)
        {
            await using var orden = new NpgsqlCommand(
                "SELECT has_table_privilege(@rol, 'public.\"UsuariosControlAccesoCentro\"', @privilegio)", propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("privilegio", privilegio);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        foreach (var privilegio in new[] { "SELECT", "INSERT", "DELETE" })
            (await Tabla("cae_app_runtime", privilegio)).Should().BeTrue($"runtime: {privilegio}");
        (await Tabla("cae_app_runtime", "UPDATE")).Should().BeFalse("asignar es insertar y retirar es borrar: no hay UPDATE");
        (await Tabla("cae_app_runtime", "TRUNCATE")).Should().BeFalse();

        (await Tabla("cae_app_soporte", "SELECT")).Should().BeTrue();
        foreach (var privilegio in new[] { "INSERT", "UPDATE", "DELETE" })
            (await Tabla("cae_app_soporte", privilegio)).Should().BeFalse($"Soporte: {privilegio}");
        foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
            (await Tabla("cae_app_aprovisionamiento", privilegio)).Should().BeFalse($"aprovisionamiento: {privilegio}");
    }

    [Fact]
    public async Task Cada_Tenant_ve_solo_sus_filas_y_no_borra_las_de_otro()
    {
        await AsignarAsync(_x.Id, _usuarioX, _portero, _centroX1);
        await AsignarAsync(_y.Id, _usuarioY, _portero, _centroY);

        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().Equal(_centroX1);
        (await CentrosDeAsync(_y.Id, _usuarioY, _portero)).Should().Equal(_centroY);

        // Bajo el Tenant Y, DELETE no alcanza la fila de X: 0 filas, sin error.
        await using (var contexto = ContextoRuntime(_y.Id, _usuarioY))
            (await contexto.Database.ExecuteSqlRawAsync(
                "DELETE FROM \"UsuariosControlAccesoCentro\" WHERE \"CentroId\" = {0}", _centroX1)).Should().Be(0);

        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().Equal(new[] { _centroX1 }, "la fila de X sigue ahí");
    }

    [Fact]
    public async Task El_runtime_no_escribe_con_el_Tenant_de_otro()
    {
        await using var contexto = ContextoRuntime(_x.Id, _usuarioX);

        var error = (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(
                    "INSERT INTO \"UsuariosControlAccesoCentro\" (\"Id\", \"TenantId\", \"UsuarioId\", \"CentroId\") VALUES ({0}, {1}, {2}, {3})",
                    Guid.NewGuid(), _y.Id, _portero, _centroY)).Should().ThrowAsync<PostgresException>())
            .Which;

        error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "la política rechaza la fila con el Tenant de otro");
    }

    [Fact]
    public async Task La_clave_foranea_compuesta_impide_asignar_un_Centro_de_otro_Tenant()
    {
        await using var contexto = ContextoRuntime(_x.Id, _usuarioX);
        contexto.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(_portero, _centroY));

        var error = (await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
            .Which.InnerException.Should().BeOfType<PostgresException>().Subject;

        error.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    [Fact]
    public async Task No_hay_dos_filas_iguales_para_la_misma_persona_y_el_mismo_Centro()
    {
        await AsignarAsync(_x.Id, _usuarioX, _portero, _centroX1);

        await using var contexto = ContextoRuntime(_x.Id, _usuarioX);
        contexto.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(_portero, _centroX1));

        var error = (await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
            .Which.InnerException.Should().BeOfType<PostgresException>().Subject;

        (error.SqlState, error.ConstraintName).Should().Be(
            (PostgresErrorCodes.UniqueViolation, "IX_UsuariosControlAccesoCentro_Unico"));
    }

    [Fact]
    public async Task Dos_altas_disjuntas_para_la_misma_cuenta_se_serializan_y_la_segunda_devuelve_conflicto()
    {
        await SembrarCuentaDeControlDeAccesoAsync();
        var tenantActual = new TenantActualAmbiental { TenantId = _x.Id };
        var primerActor = new CurrentUserServiceFalso(_usuarioX, Roles.Administrador, _x.Id, papel: PapelActivo.TenantDeOrigen);
        var segundoActor = new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador, _x.Id, papel: PapelActivo.TenantDeOrigen);
        await using var primero = Contexto(tenantActual, primerActor);
        await using var segundo = Contexto(tenantActual, segundoActor);

        // Las dos selecciones parten de vacío; las altas disjuntas no chocan con el índice único.
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var pausa = new GuardadoAntesDeConfirmar(primero);
        var guardados = new List<Task<Result>>
        {
            EjecutarGuardadoAsync(primero, primerActor, tenantActual, new(_portero, [_centroX1], []), pausa, plazo.Token),
        };
        Result[] resultados;
        try
        {
            var pid = await pausa.PidDelGuardado.Task.WaitAsync(TimeSpan.FromSeconds(20), plazo.Token);
            var segundoGuardado = EjecutarGuardadoAsync(segundo, segundoActor, tenantActual, new(_portero, [_centroX2], []), segundo, plazo.Token);
            guardados.Add(segundoGuardado);
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, segundoGuardado,
                "el segundo guardado espera al candado de la misma cuenta en el Tenant propietario");
        }
        finally
        {
            pausa.Reanudar.TrySetResult();
            resultados = await Task.WhenAll(guardados);
        }

        resultados[0].EsExitoso.Should().BeTrue();
        resultados[1].Error.Should().Be(ControlAccesoErrores.CambioConcurrente);
        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().Equal(_centroX1);
    }

    [Fact]
    public async Task El_guardado_recupera_su_confirmacion_sin_repetirse()
    {
        await SembrarCuentaDeControlDeAccesoAsync();
        var tenant = new TenantActualAmbiental { TenantId = _x.Id };
        var actor = new CurrentUserServiceFalso(_usuarioX, Roles.Administrador, _x.Id, papel: PapelActivo.TenantDeOrigen);
        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            await using var otra = Contexto(tenant, actor);
            var retirada = await EjecutarGuardadoAsync(otra, actor, tenant, new(_portero, [], [_centroX1]), otra, default);
            retirada.EsExitoso.Should().BeTrue(retirada.Error.Mensaje);
        });
        await using var contexto = Contexto(tenant, actor, perdida);

        var resultado = await EjecutarGuardadoAsync(contexto, actor, tenant, new(_portero, [_centroX1], []), contexto, default);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        perdida.IntercaladaTerminada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().BeEmpty("la retirada posterior se conserva");
    }

    [Fact]
    public async Task Guardar_la_misma_seleccion_sin_respuesta_de_confirmacion_termina_como_sin_cambios()
    {
        await SembrarCuentaDeControlDeAccesoAsync();
        var tenant = new TenantActualAmbiental { TenantId = _x.Id };
        var actor = new CurrentUserServiceFalso(_usuarioX, Roles.Administrador, _x.Id, papel: PapelActivo.TenantDeOrigen);
        await using (var preparacion = Contexto(tenant, actor))
        {
            var alta = await EjecutarGuardadoAsync(preparacion, actor, tenant, new(_portero, [_centroX1], []), preparacion, default);
            alta.EsExitoso.Should().BeTrue(alta.Error.Mensaje);
        }

        var perdida = new PerdidaDeRespuestaDelCommit();
        await using var contexto = Contexto(tenant, actor, perdida);

        var resultado = await EjecutarGuardadoAsync(
            contexto, actor, tenant, new(_portero, [_centroX1], [_centroX1]), contexto, default);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        perdida.Provocada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().Equal(_centroX1);
    }

    [Fact]
    public async Task La_cartera_universal_permite_retirar_la_baja_aunque_la_Empresa_titular_del_Centro_no_tenga_marca_de_Cliente_empresarial()
    {
        await SembrarCuentaDeControlDeAccesoAsync();
        var empresa = Empresa.CrearComoContraparte("Empresa titular del Centro", "B10380210");
        var centro = new Centro(empresa.Id, empresa.Id, "Planta sin marca");
        await using (var datos = Contexto(_x.Id))
        {
            datos.Empresas.Add(empresa);
            datos.Centros.Add(centro);
            var ahora = DateTime.UtcNow;
            var operacion = AsignacionOperacion.Raiz(_x.Id, ServicioCae.Outbound, ahora, ahora);
            datos.AsignacionesOperacion.Add(operacion);
            datos.AsignacionesCartera.Add(AsignacionCartera.Interna(
                operacion, _usuarioX, AmbitoAsignacion.Universal, ahora, null, ahora));
            await datos.SaveChangesAsync();
        }
        await AsignarAsync(_x.Id, _usuarioX, _portero, centro.Id);
        await using (var datos = ContextoRuntime(_x.Id, _usuarioX))
            await DarDeBajaAsync(datos, _usuarioX, [centro.Id]);

        var tenant = new TenantActualAmbiental { TenantId = _x.Id };
        var actor = new CurrentUserServiceFalso(_usuarioX, Roles.GestorCae, _x.Id, papel: PapelActivo.TenantDeOrigen);
        await using var contexto = Contexto(tenant, actor);
        var cartera = new AlcanceDatosService(contexto, actor, tenant, new SesionPrivilegiadaAusente());
        (await cartera.AlcanzaElTenantEnteroAsync()).Should().BeTrue();
        (await cartera.ClienteVisibleAsync(empresa.Id)).Should().BeFalse();
        var lectura = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
            new UsuarioControlAccesoCentroRepository(contexto), contexto, cartera, new AutorizacionInbound(actor));
        var baja = (await lectura.Handle(new(_portero), default)).Should().ContainSingle().Which;
        baja.CentroId.Should().Be(centro.Id);
        baja.Nombre.Should().Be(centro.Nombre);
        baja.SoloSalida.Should().BeTrue();

        var retirar = new AsignarCentrosControlAccesoCommand(_portero, [], [centro.Id]) { CentroIdsDeBajaDePartida = [centro.Id] };
        (await EjecutarGuardadoAsync(contexto, actor, tenant, retirar, contexto, default)).EsExitoso.Should().BeTrue();
        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.CoordinadorCae)]
    public async Task Retirar_la_baja_visible_conserva_la_invisible_y_la_de_otro_Tenant_sin_revelarlas(string rol)
    {
        await SembrarCuentaDeControlDeAccesoAsync();
        await using (var datos = Contexto(_x.Id))
        {
            var ahora = DateTime.UtcNow;
            var empresa = await datos.Centros.Where(c => c.Id == _centroX1).Select(c => c.ClienteId).SingleAsync();
            var operacion = AsignacionOperacion.Interna(_x.Id, ServicioCae.Outbound,
                AmbitoAsignacion.DeRelacionCliente(empresa), ahora, null, ahora);
            datos.AsignacionesOperacion.Add(operacion);
            datos.AsignacionesCartera.Add(AsignacionCartera.Interna(
                operacion, _usuarioX, AmbitoAsignacion.Universal, ahora, null, ahora));
            await datos.SaveChangesAsync();
        }
        await AsignarAsync(_x.Id, _usuarioX, _portero, _centroX1);
        await AsignarAsync(_x.Id, _usuarioX, _portero, _centroX2);
        await AsignarAsync(_y.Id, _usuarioY, _portero, _centroY);
        await using (var x = ContextoRuntime(_x.Id, _usuarioX))
            await DarDeBajaAsync(x, _usuarioX, [_centroX1, _centroX2]);
        await using (var y = ContextoRuntime(_y.Id, _usuarioY))
            await DarDeBajaAsync(y, _usuarioY, [_centroY]);

        var tenant = new TenantActualAmbiental { TenantId = _x.Id };
        var actor = new CurrentUserServiceFalso(_usuarioX, rol, _x.Id, papel: PapelActivo.TenantDeOrigen);
        await using (var contexto = Contexto(tenant, actor))
        {
            var cartera = new AlcanceDatosService(contexto, actor, tenant, new SesionPrivilegiadaAusente());
            (await cartera.ObtenerCentroIdsParaGestionAsync()).Should().BeEmpty();
            var repositorio = new UsuarioControlAccesoCentroRepository(contexto);
            var lectura = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
                repositorio, contexto, cartera, new AutorizacionInbound(actor));
            var visible = (await lectura.Handle(new(_portero), default)).Should().ContainSingle().Which;
            visible.CentroId.Should().Be(_centroX1);
            visible.SoloSalida.Should().BeTrue();
            (await repositorio.CentrosDeBajaAsignadosAsync([_centroY])).Should().BeEmpty();
        }

        var retirar = new AsignarCentrosControlAccesoCommand(_portero, [], [_centroX1]) { CentroIdsDeBajaDePartida = [_centroX1] };
        (await GuardarAsync(retirar)).EsExitoso.Should().BeTrue();
        (await GuardarAsync(new(_portero, [], []))).EsExitoso.Should().BeTrue();
        foreach (var id in new[] { _centroX1, _centroX2, _centroY, Guid.NewGuid() })
            (await GuardarAsync(new(_portero, [id], []))).Error.Should().Be(ControlAccesoErrores.CentroNoEncontrado);

        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().Equal(_centroX2);

        // Con acceso total se puede ver y retirar la otra baja de X, pero nunca la de Y.
        var administrador = new CurrentUserServiceFalso(Guid.NewGuid(), Roles.Administrador, _x.Id, papel: PapelActivo.TenantDeOrigen);
        await using (var contexto = Contexto(tenant, administrador))
        {
            var total = new AlcanceDatosService(contexto, administrador, tenant, new SesionPrivilegiadaAusente());
            (await total.ObtenerCentroIdsParaGestionAsync()).Should().BeNull();
            var lectura = new ObtenerCentrosDeControlAccesoDeUsuarioQueryHandler(
                new UsuarioControlAccesoCentroRepository(contexto), contexto, total, new AutorizacionInbound(administrador));
            var visible = (await lectura.Handle(new(_portero), default)).Should().ContainSingle().Which;
            visible.CentroId.Should().Be(_centroX2);
            visible.SoloSalida.Should().BeTrue();
            var comando = new AsignarCentrosControlAccesoCommand(_portero, [], [_centroX2]) { CentroIdsDeBajaDePartida = [_centroX2] };
            (await EjecutarGuardadoAsync(contexto, administrador, tenant, comando, contexto, default)).EsExitoso.Should().BeTrue();
        }
        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().BeEmpty();
        (await CentrosDeAsync(_y.Id, _usuarioY, _portero)).Should().Equal(_centroY);

        async Task<Result> GuardarAsync(AsignarCentrosControlAccesoCommand comando)
        {
            await using var contexto = Contexto(tenant, actor);
            return await EjecutarGuardadoAsync(contexto, actor, tenant, comando, contexto, default);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_guardado_espera_a_la_baja_y_rechaza_el_alta_o_la_retirada_sin_aviso(bool retirar)
    {
        await SembrarCuentaDeControlDeAccesoAsync();
        if (retirar)
            await AsignarAsync(_x.Id, _usuarioX, _portero, _centroX1);
        var tenant = new TenantActualAmbiental { TenantId = _x.Id };
        var actor = new CurrentUserServiceFalso(_usuarioX, Roles.Administrador, _x.Id, papel: PapelActivo.TenantDeOrigen);
        await using var gestion = Contexto(tenant, actor);
        await using var baja = await gestion.Database.BeginTransactionAsync();
        await DarDeBajaAsync(gestion, _usuarioX, [_centroX1]);
        var pid = ((NpgsqlConnection)gestion.Database.GetDbConnection()).ProcessID;

        await using var otra = Contexto(tenant, actor);
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        AsignarCentrosControlAccesoCommand comando = retirar ? new(_portero, [], [_centroX1]) : new(_portero, [_centroX1], []);
        var guardado = EjecutarGuardadoAsync(otra, actor, tenant, comando, otra, plazo.Token);
        Result resultado;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, guardado, "el guardado espera a la baja del Centro");
        }
        finally
        {
            await baja.CommitAsync();
            resultado = await guardado;
        }

        resultado.Error.Should().Be(retirar ? ControlAccesoErrores.CambioConcurrente : ControlAccesoErrores.CentroNoEncontrado);
        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().Equal(comando.CentroIdsDePartida);
    }

    private static async Task DarDeBajaAsync(CaeManagerDbContext contexto, Guid usuario, Guid[] ids)
    {
        var centros = await contexto.Centros.Where(c => ids.Contains(c.Id)).ToListAsync();
        centros.Should().HaveCount(ids.Length);
        foreach (var centro in centros)
            centro.MarcarComoEliminado(usuario);
        await new CentroRepository(contexto).GuardarBajasAsync(ids, ct => contexto.SaveChangesAsync(ct), default);
    }

    private static async Task<Result> EjecutarGuardadoAsync(CaeManagerDbContext contexto, ICurrentUserService actor,
        ITenantActual tenantActual, AsignarCentrosControlAccesoCommand comando,
        IUnitOfWork guardado, CancellationToken cancellationToken)
    {
        using var usuarios = new UserManager<ApplicationUser>(new AlmacenUsuarios(contexto, tenantActual),
            Options.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(), [], [],
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<ApplicationUser>>.Instance);
        var directorio = new DirectorioUsuariosTenant(usuarios, contexto, tenantActual, new PuertaAccesoDatos(), contexto, actor);
        var cartera = new AlcanceDatosService(contexto, actor, tenantActual, new SesionPrivilegiadaAusente());
        var handler = new AsignarCentrosControlAccesoCommandHandler(
            new UsuarioControlAccesoCentroRepository(contexto), directorio, contexto, cartera,
            tenantActual, guardado, new AutorizacionInbound(actor), new TransaccionDeComando(contexto));

        return await handler.Handle(comando, cancellationToken);
    }

    [Fact]
    public async Task En_otro_Centro_del_mismo_Tenant_la_persona_no_tiene_asignacion()
    {
        await AsignarAsync(_x.Id, _usuarioX, _portero, _centroX1);

        (await CentrosDeAsync(_x.Id, _usuarioX, _portero)).Should().NotContain(_centroX2);
    }

    [Fact]
    public async Task Un_Centro_con_asignaciones_no_se_borra_en_silencio()
    {
        await AsignarAsync(_x.Id, _usuarioX, _portero, _centroX1);

        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var orden = new NpgsqlCommand("DELETE FROM \"Centros\" WHERE \"Id\" = @id", propietario);
        orden.Parameters.AddWithValue("id", _centroX1);

        (await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.RestrictViolation, "la FK es Restrict: Postgres la señala con 23001, no con 23503 (NoAction)");
    }

    private async Task AsignarAsync(Guid tenantId, Guid actor, Guid portero, Guid centroId)
    {
        await using var contexto = ContextoRuntime(tenantId, actor);
        contexto.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(portero, centroId));
        await contexto.SaveChangesAsync();
    }

    private async Task SembrarCuentaDeControlDeAccesoAsync()
    {
        await using var contexto = Contexto(_x.Id);
        var rolId = await contexto.Roles.Where(r => r.Name == Roles.ControlAcceso).Select(r => r.Id).SingleAsync();
        contexto.Users.Add(new ApplicationUser
        {
            Id = _portero,
            TenantId = _x.Id,
            UserName = "porteria@caemanager.local",
            NormalizedUserName = "PORTERIA@CAEMANAGER.LOCAL",
            NombreCompleto = "Cuenta de portería",
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _portero, RoleId = rolId });
        await contexto.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<Guid>> CentrosDeAsync(Guid tenantId, Guid actor, Guid portero)
    {
        await using var contexto = ContextoRuntime(tenantId, actor);
        return await contexto.UsuariosControlAccesoCentro.Where(a => a.UsuarioId == portero).Select(a => a.CentroId).ToListAsync();
    }

    private CaeManagerDbContext ContextoRuntime(Guid tenantId, Guid usuario) => Contexto(tenantId, usuario);

    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null) =>
        Contexto(new TenantActualAmbiental { TenantId = tenantId },
            usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: tenantId) : null);

    // Con «perdida»: estrategia de reintentos y auditoría, como en la aplicación (la recuperación la usa de testigo).
    private CaeManagerDbContext Contexto(ITenantActual tenant, ICurrentUserService? actual, PerdidaDeRespuestaDelCommit? perdida = null)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            actual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n =>
            {
                n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (perdida is not null) n.EnableRetryOnFailure(1);
            });
        if (perdida is not null)
            opciones.AddInterceptors(perdida,
                new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioX))));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (actual is not null)
            opciones.AddInterceptors(
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), actual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class GuardadoAntesDeConfirmar(CaeManagerDbContext contexto) : IUnitOfWork
    {
        public TaskCompletionSource<int> PidDelGuardado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reanudar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var guardadas = await contexto.SaveChangesAsync(cancellationToken);
            PidDelGuardado.TrySetResult(((NpgsqlConnection)contexto.Database.GetDbConnection()).ProcessID);
            await Reanudar.Task.WaitAsync(cancellationToken);
            return guardadas;
        }
    }

    private sealed class SinTenantSeleccionado : CaeManager.Application.Common.IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
