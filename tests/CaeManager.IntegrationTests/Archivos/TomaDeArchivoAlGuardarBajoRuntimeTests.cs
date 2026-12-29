using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Archivos;

/// <summary>
/// Un guardado que estrena un archivo subido quita su apunte en la misma transacción (issue #2123), como
/// <c>cae_app_runtime</c> y contra PostgreSQL: es el candado de fila de la base lo que se prueba. Quien borra se representa con
/// su propia conexión, que toma la fila igual que él.
/// </summary>
public class TomaDeArchivoAlGuardarBajoRuntimeTests : IAsyncLifetime
{
    private const string TomarFila = """DELETE FROM "ArchivosPendientesDeReferencia" WHERE "Clave" = @clave""";

    private EscenaDeArchivosApuntados _escena = null!;
    private TenantDePrueba _tenant = null!;
    private readonly SeleccionDePrueba _seleccion = new();

    public async Task InitializeAsync()
    {
        _escena = await EscenaDeArchivosApuntados.CrearAsync(s => s.AddSingleton<IClienteActivoSeleccionado>(_seleccion));
        _tenant = await _escena.SembrarTenantAsync("Tenant A");
    }

    public async Task DisposeAsync() => await _escena.DisposeAsync();

    [Fact]
    public async Task Con_la_conexion_firmada_para_A_se_rechaza_la_fila_de_B_y_sigue_su_apunte()
    {
        var b = await _escena.SembrarTenantAsync("Tenant B");
        var clave = await _escena.SubirAsync(b.Id);
        (await _escena.ApuntadoAsync(clave)).Should().BeTrue();

        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_escena.Arnes.CadenaPropietario));
        await conexion.OpenAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tenant.Id, usuarioId: Guid.NewGuid());
        // Solo el interceptor de archivos. El sellado normal volvería a firmar el Tenant del lote.
        await using var servicios = new ServiceCollection().AddSingleton<IFileStorageService>(_escena.Almacen).BuildServiceProvider();
        await using var db = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion)
                .AddInterceptors(new TomaDeArchivoApuntadoInterceptor(servicios)).Options,
            BaseDatosPostgresDePruebas.ProteccionDePruebas, new TenantActualAmbiental { TenantId = _tenant.Id });
        db.Documentos.Add(b.Documento(clave)).Property(d => d.TenantId).CurrentValue = b.Id;

        var fallo = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
        fallo.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await _escena.DocumentosConAsync(clave)).Should().Be(0);
        (await _escena.ApuntadoAsync(clave)).Should().BeTrue();
    }

    [Fact]
    public async Task Con_contexto_firmado_de_A_el_guardado_de_B_falla_y_conserva_el_apunte_de_B()
    {
        var b = await _escena.SembrarTenantAsync("Tenant B");
        var clave = await _escena.SubirAsync(b.Id);
        await _escena.EnElTenantAsync(b.Id, db => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await ContextoRlsDePruebas.FijarAsync((NpgsqlConnection)db.Database.GetDbConnection(), _tenant.Id, local: true);
            (await db.Database.SqlQuery<bool>($"""
                SELECT current_user = 'cae_app_runtime' AND public.app_ctx_tenant_id() = {_tenant.Id} AS "Value"
                """).SingleAsync()).Should().BeTrue();
            db.Add(b.Documento(clave));
            var error = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            Causas(error.Which).OfType<PostgresException>().Single().SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            _escena.Almacen.Consultados.Should().NotContain(clave, "el DELETE bajo RLS no tomó el apunte de B");
            await tx.RollbackAsync();
        }));
        (await _escena.DocumentosConAsync(clave)).Should().Be(0);
        (await _escena.ApuntadoAsync(clave)).Should().BeTrue();
    }

    [Fact]
    public async Task Guardar_quita_el_apunte_de_lo_que_estrena_y_deja_los_demas()
    {
        var usada = await _escena.SubirAsync(_tenant.Id);
        var otra = await _escena.SubirAsync(_tenant.Id);
        var logo = await _escena.SubirAsync(_tenant.Id, clave: $"{_tenant.Id:N}/{Guid.NewGuid():N}.png");

        await _escena.EnElTenantAsync(_tenant.Id, async db =>
        {
            db.Add(_tenant.Documento(usada));
            (await db.Set<Tenant>().SingleAsync(t => t.Id == _tenant.Id)).EstablecerLogo(logo, "0123456789abcdef", DateTime.UtcNow);
            await db.SaveChangesAsync();
            db.Database.AutoTransactionBehavior.Should().Be(AutoTransactionBehavior.WhenNeeded, "se repone al terminar");
        });

        (await _escena.DocumentosConAsync(usada)).Should().Be(1);
        (await _escena.ApuntadoAsync(usada)).Should().BeFalse();
        (await _escena.ApuntadoAsync(logo)).Should().BeFalse("el logotipo es una columna del propio Tenant");
        (await _escena.ApuntadoAsync(otra)).Should().BeTrue();
        _escena.Almacen.Consultados.Should().BeEquivalentTo([usada, logo]);
    }

    [Fact]
    public async Task El_guardado_sincrono_tambien_lo_quita()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);

        await _escena.EnElTenantAsync(_tenant.Id, db =>
        {
            db.Add(_tenant.Documento(clave));
            db.SaveChanges();
            return Task.CompletedTask;
        });

        (await _escena.DocumentosConAsync(clave)).Should().Be(1);
        (await _escena.ApuntadoAsync(clave)).Should().BeFalse();
    }

    [Fact]
    public async Task Cambiar_el_archivo_de_un_Documento_toma_el_nuevo_y_editar_otra_cosa_no_mira_el_almacen()
    {
        var primera = await _escena.SubirAsync(_tenant.Id);
        var segunda = await _escena.SubirAsync(_tenant.Id);
        var documento = _tenant.Documento(primera);
        await _escena.EnElTenantAsync(_tenant.Id, db => { db.Add(documento); return db.SaveChangesAsync(); });
        _escena.Almacen.Consultados.Clear();

        await _escena.EnElTenantAsync(_tenant.Id, async db =>
        {
            var guardado = await db.Documentos.SingleAsync(d => d.Id == documento.Id);
            db.Entry(guardado).Property(nameof(Documento.FechaEmision)).CurrentValue = guardado.FechaEmision.AddDays(1);
            await db.SaveChangesAsync();
            _escena.Almacen.Consultados.Should().BeEmpty();

            db.Entry(guardado).Property(nameof(Documento.ArchivoUrl)).CurrentValue = segunda;
            await db.SaveChangesAsync();
        });

        (await _escena.ApuntadoAsync(segunda)).Should().BeFalse();
        _escena.Almacen.Consultados.Should().Equal(segunda);
    }

    [Fact]
    public async Task Dos_Documentos_pueden_compartir_el_archivo_y_el_segundo_no_encuentra_apunte()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);

        for (var i = 0; i < 2; i++)
            await _escena.EnElTenantAsync(_tenant.Id, db => { db.Add(_tenant.Documento(clave)); return db.SaveChangesAsync(); });

        (await _escena.DocumentosConAsync(clave)).Should().Be(2);
        _escena.Almacen.Consultados.Should().ContainSingle("sin apunte ningún barrido toca el archivo, y no se mira el disco");
    }

    /// <summary>El almacén abre las dos formas como el mismo archivo, y el apunte lleva la suya.</summary>
    [Fact]
    public async Task Una_clave_escrita_de_otra_forma_toma_el_apunte_de_su_archivo()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);
        var deOtraForma = clave.Replace("/", "/x/y/");

        await _escena.EnElTenantAsync(_tenant.Id, db => { db.Add(_tenant.Documento(deOtraForma)); return db.SaveChangesAsync(); });

        (await _escena.DocumentosConAsync(deOtraForma)).Should().Be(1, "la fila guarda lo que se le dio");
        (await _escena.ApuntadoAsync(clave)).Should().BeFalse();
    }

    // ── Soporte TALVEG con Aprovisionamiento ─────────────────────────────────

    /// <summary>
    /// Ese rol no puede quitar apuntes ni crearlos, así que guardar el logotipo no puede depender de la tabla. Con los
    /// interceptores de producción, que es donde se vería.
    /// </summary>
    [Fact]
    public async Task Con_Aprovisionamiento_se_guarda_el_logotipo_y_no_queda_apuntado()
    {
        var logo = $"{_tenant.Id:N}/{Guid.NewGuid():N}.png";

        await ConAprovisionamientoAsync(async db =>
        {
            (await db.Set<Tenant>().SingleAsync(t => t.Id == _tenant.Id)).EstablecerLogo(logo, "0123456789abcdef", DateTime.UtcNow);
            await db.SaveChangesAsync();
            (await db.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync())
                .Should().Be("cae_app_aprovisionamiento", "control: es el rol que no tiene permiso");
        });

        (await _escena.EscalarAsync<string>("""SELECT "LogoArchivoClave" FROM "Tenants" WHERE "Id" = @id;""", ("id", _tenant.Id))).Should().Be(logo);
        (await _escena.ApuntadoAsync(logo)).Should().BeFalse("sin apunte ningún barrido puede tocarlo");
        (await _escena.EscalarAsync<bool>(
            """SELECT has_table_privilege('cae_app_aprovisionamiento', '"ArchivosPendientesDeReferencia"', 'INSERT,UPDATE,DELETE');"""))
            .Should().BeFalse("tampoco puede apuntarlo después");
    }

    [Fact]
    public async Task Con_Aprovisionamiento_ninguna_otra_columna_estrena_una_clave_sin_tomar_su_apunte()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);

        await ConAprovisionamientoAsync(async db =>
        {
            db.Add(_tenant.Documento(clave));
            var fallo = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<Exception>();
            Causas(fallo.Which).OfType<PostgresException>().Should().ContainSingle()
                .Which.Should().Match<PostgresException>(e => e.SqlState == PostgresErrorCodes.InsufficientPrivilege
                    && e.MessageText.Contains("ArchivosPendientesDeReferencia"));
        });

        (await _escena.DocumentosConAsync(clave)).Should().Be(0);
        (await _escena.ApuntadoAsync(clave)).Should().BeTrue();
    }

    /// <summary>
    /// Un rol que escribe una clave y no puede quitar su apunte ve rechazado el guardado. Solo Aprovisionamiento está así, y a
    /// propósito: lo único que guarda es el logotipo. Un rol <c>cae_*</c> nuevo tiene que decidirse aquí.
    /// </summary>
    [Fact]
    public async Task Todo_rol_que_escribe_una_clave_puede_quitar_su_apunte_salvo_el_declarado()
    {
        await using var scope = _escena.Arnes.Servicios.CreateAsyncScope();
        var modelo = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Model;
        var columnas = scope.ServiceProvider.GetRequiredService<TomaDeArchivoApuntadoInterceptor>().Campos
            .Select(c => (Tabla: modelo.FindEntityType(c.Entidad)!.GetTableName()!, Columna: c.Campo)).ToList();
        columnas.Should().HaveCount(14, "control: todas las columnas que guardan una clave");

        var roles = await _escena.EscalarAsync<string[]>(
            """
            SELECT COALESCE(array_agg(r.rolname::text ORDER BY r.rolname), '{}') FROM pg_roles r
            WHERE r.rolname LIKE 'cae\_%' AND NOT r.rolsuper
              AND NOT (has_table_privilege(r.oid, '"ArchivosPendientesDeReferencia"', 'DELETE')
                       AND has_table_privilege(r.oid, '"ArchivosPendientesDeReferencia"', 'SELECT'))
              AND EXISTS (SELECT 1 FROM unnest(@tablas, @columnas) AS c (tabla, columna)
                          WHERE has_column_privilege(r.oid, quote_ident(c.tabla), c.columna, 'INSERT')
                             OR has_column_privilege(r.oid, quote_ident(c.tabla), c.columna, 'UPDATE'));
            """, ("tablas", columnas.Select(c => c.Tabla).ToArray()), ("columnas", columnas.Select(c => c.Columna).ToArray()));

        roles.Should().Equal("cae_app_aprovisionamiento");
    }

    private static IEnumerable<Exception> Causas(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            yield return error;
    }

    private async Task ConAprovisionamientoAsync(Func<CaeManagerDbContext, Task> trabajo)
    {
        (_seleccion.SesionPrivilegiadaIdSeleccionada, _seleccion.TenantIdSeleccionado) = (Guid.NewGuid(), _tenant.Id);
        try
        {
            using var ambito = AmbitoEscrituraPrivilegiada.Establecer(_seleccion.SesionPrivilegiadaIdSeleccionada.Value, _tenant.Id);
            await _escena.EnElTenantAsync(_tenant.Id, trabajo);
        }
        finally
        {
            (_seleccion.SesionPrivilegiadaIdSeleccionada, _seleccion.TenantIdSeleccionado) = (null, null);
        }
    }

    private sealed class SeleccionDePrueba : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado { get; set; }
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada { get; set; }
    }

    // ── Un guardado que no llega a término ───────────────────────────────────

    [Fact]
    public async Task Un_guardado_que_la_base_rechaza_devuelve_el_apunte()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);

        await _escena.EnElTenantAsync(_tenant.Id, async db =>
        {
            // El tipo no existe: la clave foránea rechaza la fila después de tomar el apunte.
            db.Add(_tenant.Documento(clave, tipoId: Guid.NewGuid()));
            await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            db.Database.AutoTransactionBehavior.Should().Be(AutoTransactionBehavior.WhenNeeded);
        });

        _escena.Almacen.Consultados.Should().Equal([clave], "control: el apunte se llegó a tomar");
        (await _escena.ApuntadoAsync(clave)).Should().BeTrue();
        (await _escena.DocumentosConAsync(clave)).Should().Be(0);
    }

    [Fact]
    public async Task En_la_transaccion_del_comando_un_guardado_fallido_devuelve_el_apunte_aunque_el_resto_se_confirme()
    {
        var fallida = await _escena.SubirAsync(_tenant.Id);
        var buena = await _escena.SubirAsync(_tenant.Id);

        await _escena.EnElTenantAsync(_tenant.Id, db => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaccion = await db.Database.BeginTransactionAsync();
            db.Add(_tenant.Documento(fallida, tipoId: Guid.NewGuid()));
            await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            db.ChangeTracker.Clear();
            db.Add(_tenant.Documento(buena));
            await db.SaveChangesAsync();
            await transaccion.CommitAsync();
        }));

        (await _escena.ApuntadoAsync(fallida)).Should().BeTrue();
        (await _escena.ApuntadoAsync(buena)).Should().BeFalse();
        (await _escena.DocumentosConAsync(buena)).Should().Be(1);
    }

    /// <summary>Quien captura el fallo podría confirmar lo demás, y con ello el apunte ya quitado.</summary>
    [Fact]
    public async Task Sin_puntos_de_guardado_en_la_transaccion_del_comando_no_llega_a_tomar_nada()
    {
        var clave = await _escena.SubirAsync(_tenant.Id, existe: false);

        await _escena.EnElTenantAsync(_tenant.Id, db => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.Database.AutoSavepointsEnabled = false;
            await using var transaccion = await db.Database.BeginTransactionAsync();
            db.Add(_tenant.Documento(clave));
            await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*puntos de guardado*");
            await transaccion.CommitAsync();
        }));

        (await _escena.ApuntadoAsync(clave)).Should().BeTrue();
        _escena.Almacen.Consultados.Should().BeEmpty();
    }

    /// <summary>
    /// EF no abre transacción para un guardado de un solo comando, y sin ella el apunte se perdería aunque el guardado fallara.
    /// Hoy la auditoría añade siempre otro comando, así que se mide con un contexto que solo lleva este interceptor. Con
    /// transacción del llamador, además, un choque de concurrencia no la aborta: quien lo captura puede confirmar el resto.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_guardado_de_un_solo_comando_tambien_devuelve_el_apunte_si_choca(bool conTransaccionDelLlamador)
    {
        var documento = _tenant.Documento(await _escena.SubirAsync(_tenant.Id));
        await _escena.EnElTenantAsync(_tenant.Id, db => { db.Add(documento); return db.SaveChangesAsync(); });
        var nueva = await _escena.SubirAsync(_tenant.Id);
        await using var servicios = new ServiceCollection().AddSingleton<IFileStorageService>(_escena.Almacen).BuildServiceProvider();
        await using var solo = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(_escena.Arnes.CadenaPropietario)
                .AddInterceptors(new TomaDeArchivoApuntadoInterceptor(servicios)).Options,
            BaseDatosPostgresDePruebas.ProteccionDePruebas, new TenantActualAmbiental { TenantId = _tenant.Id });

        await using var transaccion = conTransaccionDelLlamador ? await solo.Database.BeginTransactionAsync() : null;
        var leido = await solo.Documentos.SingleAsync(d => d.Id == documento.Id);
        await _escena.ComoPropietarioAsync("""DELETE FROM "Documentos" WHERE "Id" = @id;""", ("id", documento.Id));
        solo.Entry(leido).Property(nameof(Documento.ArchivoUrl)).CurrentValue = nueva;
        await FluentActions.Awaiting(() => solo.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        if (transaccion is not null)
            await transaccion.CommitAsync();

        _escena.Almacen.Consultados.Should().Contain(nueva, "control: el apunte se llegó a tomar");
        (await _escena.ApuntadoAsync(nueva)).Should().BeTrue();
        solo.Database.AutoTransactionBehavior.Should().Be(AutoTransactionBehavior.WhenNeeded, "también se repone tras un choque");
    }

    [Fact]
    public async Task Si_EF_repite_el_guardado_el_apunte_se_vuelve_a_tomar()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);
        // La primera inserción falla con un error transitorio, que la estrategia de EF repite por dentro del mismo SaveChanges.
        await _escena.ComoPropietarioAsync(
            """
            CREATE SEQUENCE intentos_de_prueba;
            GRANT USAGE ON SEQUENCE intentos_de_prueba TO PUBLIC;
            CREATE FUNCTION falla_la_primera_vez() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('public.intentos_de_prueba') = 1 THEN RAISE EXCEPTION 'transitorio' USING ERRCODE = '40001'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER falla_la_primera_vez BEFORE INSERT ON "Documentos" FOR EACH ROW EXECUTE FUNCTION falla_la_primera_vez();
            """);

        await _escena.EnElTenantAsync(_tenant.Id, db => { db.Add(_tenant.Documento(clave)); return db.SaveChangesAsync(); });

        (await _escena.EscalarAsync<long>("SELECT last_value FROM intentos_de_prueba;")).Should().Be(2, "control: hubo dos intentos");
        (await _escena.DocumentosConAsync(clave)).Should().Be(1);
        (await _escena.ApuntadoAsync(clave)).Should().BeFalse("el primer ROLLBACK lo devolvió y el segundo intento lo quita");
    }

    // ── El archivo que ya no está, o que no se puede mirar ───────────────────

    [Fact]
    public async Task Con_el_archivo_borrado_no_se_guarda_y_la_clave_queda_inservible_tambien_despues()
    {
        var clave = await _escena.SubirAsync(_tenant.Id, existe: false);

        for (var i = 0; i < 2; i++)
            await _escena.EnElTenantAsync(_tenant.Id, async db =>
            {
                db.Add(_tenant.Documento(clave));
                var fallo = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<ArchivoSubidoNoDisponibleException>();
                fallo.Which.Error.Codigo.Should().Be(ArchivoSubidoNoDisponibleException.CodigoAusente);

                // El mismo contexto sirve después: el lote fallido no se queda en él.
                var otra = await _escena.SubirAsync(_tenant.Id);
                db.Add(_tenant.Documento(otra));
                await db.SaveChangesAsync();
                (await _escena.DocumentosConAsync(otra)).Should().Be(1);
            });

        (await _escena.DocumentosConAsync(clave)).Should().Be(0);
        (await _escena.ApuntadoAsync(clave)).Should().BeTrue();
    }

    [Fact]
    public async Task Archivo_borrado_y_transaccion_deshecha_el_siguiente_guardado_lo_nota()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);
        await _escena.EnElTenantAsync(_tenant.Id, db => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaccion = await db.Database.BeginTransactionAsync();
            db.Add(_tenant.Documento(clave));
            await db.SaveChangesAsync();
            await transaccion.RollbackAsync();
        }));
        (await _escena.ApuntadoAsync(clave)).Should().BeTrue();
        _escena.Almacen.Existentes.TryRemove(clave, out _).Should().BeTrue();

        await _escena.EnElTenantAsync(_tenant.Id, async db =>
        {
            db.Add(_tenant.Documento(clave));
            await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<ArchivoSubidoNoDisponibleException>();
        });

        (await _escena.DocumentosConAsync(clave)).Should().Be(0);
    }

    [Fact]
    public async Task Con_el_almacen_caido_no_se_guarda_y_no_se_dice_que_el_archivo_falte()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);
        _escena.Almacen.Caido = true;

        await _escena.EnElTenantAsync(_tenant.Id, async db =>
        {
            db.Add(_tenant.Documento(clave));
            var fallo = await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<ArchivoSubidoNoDisponibleException>();
            fallo.Which.Error.Codigo.Should().Be(ArchivoSubidoNoDisponibleException.CodigoSinComprobar);
        });
        (await _escena.DocumentosConAsync(clave)).Should().Be(0);

        // Cuando vuelve, la misma clave se guarda.
        _escena.Almacen.Caido = false;
        await _escena.EnElTenantAsync(_tenant.Id, db => { db.Add(_tenant.Documento(clave)); return db.SaveChangesAsync(); });
        (await _escena.DocumentosConAsync(clave)).Should().Be(1);
    }

    // ── A la vez que otro ────────────────────────────────────────────────────

    [Fact]
    public async Task Si_otro_ha_tomado_la_fila_el_guardado_espera_y_ve_que_el_archivo_ya_no_esta()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);
        await using var otro = new NpgsqlConnection(_escena.Arnes.CadenaPropietario);
        await otro.OpenAsync();
        await using var suTransaccion = await otro.BeginTransactionAsync();
        (await EscenaDeArchivosApuntados.Comando(otro, TomarFila, ("clave", clave)).ExecuteNonQueryAsync()).Should().Be(1);

        var guardado = _escena.EnElTenantAsync(_tenant.Id, db => { db.Add(_tenant.Documento(clave)); return db.SaveChangesAsync(); });
        await _escena.EsperarBloqueadoAsync();
        _escena.Almacen.Consultados.Should().BeEmpty("no se mira el archivo hasta tener la fila");
        _escena.Almacen.Existentes.TryRemove(clave, out _);
        await suTransaccion.RollbackAsync();

        await FluentActions.Awaiting(() => guardado).Should().ThrowAsync<ArchivoSubidoNoDisponibleException>();
        (await _escena.DocumentosConAsync(clave)).Should().Be(0);
    }

    [Fact]
    public async Task Si_el_guardado_va_primero_el_otro_no_consigue_la_fila_ni_antes_ni_despues()
    {
        var clave = await _escena.SubirAsync(_tenant.Id);
        await _escena.EnElTenantAsync(_tenant.Id, db => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaccion = await db.Database.BeginTransactionAsync();
            db.Add(_tenant.Documento(clave));
            await db.SaveChangesAsync();

            // El Documento todavía no se ve desde fuera, así que solo la fila puede avisar.
            (await _escena.DocumentosConAsync(clave)).Should().Be(0);
            var sinEspera = () => _escena.ComoPropietarioAsync("SET lock_timeout = '300ms'; " + TomarFila, ("clave", clave));
            (await sinEspera.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
            await transaccion.CommitAsync();
        }));

        (await _escena.ComoPropietarioAsync(TomarFila, ("clave", clave))).Should().Be(0);
        (await _escena.DocumentosConAsync(clave)).Should().Be(1);
    }

    [Fact]
    public async Task Guardados_simultaneos_con_las_mismas_claves_en_otro_orden_no_se_bloquean_entre_si()
    {
        var bloqueosAntes = await BloqueosMutuosAsync();
        for (var vuelta = 0; vuelta < 15; vuelta++)
        {
            var claves = new List<string>();
            for (var i = 0; i < 6; i++)
                claves.Add(await _escena.SubirAsync(_tenant.Id));

            Task Guardar(IEnumerable<string> orden) => Task.Run(() => _escena.EnElTenantAsync(_tenant.Id, db =>
            {
                db.AddRange(orden.Select(c => _tenant.Documento(c)));
                return db.SaveChangesAsync();
            }));
            await Task.WhenAll(Guardar(claves), Guardar(Enumerable.Reverse(claves)), Guardar(claves.OrderBy(_ => Guid.NewGuid()).ToList()));

            foreach (var clave in claves)
                (await _escena.DocumentosConAsync(clave)).Should().Be(3);
        }

        // PostgreSQL publica sus contadores con hasta un segundo de retraso.
        await Task.Delay(1500);
        (await BloqueosMutuosAsync()).Should().Be(bloqueosAntes, "EF repite el guardado tras un bloqueo mutuo y no se vería de otro modo");
    }

    private Task<long> BloqueosMutuosAsync() => _escena.EscalarAsync<long>(
        "SELECT deadlocks FROM pg_stat_database WHERE datname = current_database();");
}
