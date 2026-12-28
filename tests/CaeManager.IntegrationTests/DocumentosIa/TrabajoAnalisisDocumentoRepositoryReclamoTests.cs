using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace CaeManager.IntegrationTests.DocumentosIa;

/// <summary>
/// Prueba de sensibilidad de la auditoría de colas (2026-08-30, hallazgo
/// crítico #1): antes de <c>ReclamarSiguientePendienteAsync</c>, la
/// reclamación era un SELECT sin bloqueo de fila seguido de un UPDATE por
/// separado — dos conexiones podían leer el mismo <see cref="TrabajoAnalisisDocumento"/>
/// "Pendiente" a la vez si el advisory lock de elección de líder fallaba
/// (p. ej. su conexión se cae a mitad de un lote). Esta clase prueba
/// justo la propiedad que <c>FOR UPDATE SKIP LOCKED</c> garantiza: una
/// segunda conexión que intenta reclamar mientras la primera tiene la fila
/// bloqueada (transacción sin confirmar) no puede tomar el mismo trabajo —
/// tiene que esperar a que se libere.
///
/// <para>
/// <b>Autentica como <c>cae_app_runtime</c>, no como el propietario</b>
/// (2026-09-18, hallazgo del diseño de REC-022/outbox). Antes,
/// <see cref="CrearContexto"/> conectaba con la cadena del propietario y solo
/// registraba <see cref="TenantSelladoInterceptor"/> — nunca
/// <see cref="TenantRlsConnectionInterceptor"/>. RLS no restringe al
/// propietario de la tabla ni con <c>FORCE ROW LEVEL SECURITY</c>
/// (<c>TenantRlsConnectionInterceptor</c>, comentario de clase), así que
/// <c>app.tenant_id</c> nunca llegaba a fijarse y el aislamiento de tenant que
/// este archivo creía demostrar era, en realidad, el del filtro global de EF
/// (<c>HasQueryFilter</c>), no el de la política de PostgreSQL. Migrar
/// (DDL) sigue exigiendo el propietario — <see cref="CrearContextoPropietario"/>
/// lo aísla para eso — pero el reclamo bajo prueba corre bajo la identidad
/// real de tráfico, con los dos interceptores de producción.
/// </para>
/// </summary>
public class TrabajoAnalisisDocumentoRepositoryReclamoTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenantA = Guid.NewGuid();
    private readonly Guid _tenantB = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var dbContext = CrearContextoPropietario(_tenantA);
        await dbContext.Database.MigrateAsync();
    }

    public async Task DisposeAsync() =>
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>
    /// Solo para DDL (migrar). Las migraciones necesitan privilegios que
    /// <c>cae_app_runtime</c> no tiene, igual que en producción
    /// (<c>FabricaContextoDeBootstrap</c>) — nunca se usa para ejercitar el
    /// reclamo bajo prueba.
    /// </summary>
    private CaeManagerDbContext CrearContextoPropietario(Guid? tenantId)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private CaeManagerDbContext CrearContexto(
        Guid? tenantId, string? cadenaRuntime = null, bool reintentosCortos = false, params IInterceptor[] delante)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            // EnableRetryOnFailure como en ConfiguracionDeContexto (producción)
            // a propósito: sin esto, este test no habría detectado que
            // BeginTransactionAsync sin pasar por CreateExecutionStrategy()
            // revienta bajo NpgsqlRetryingExecutionStrategy — auditoría de
            // colas, 2026-08-30, hallazgo E2E (el reclamo fallaba en cada
            // sondeo de la app real mientras este mismo test, sin reintentos
            // activados, pasaba en verde).
            .UseNpgsql(cadenaRuntime ?? BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion), npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                // Dos reintentos sin espera, donde la prueba necesita agotarlos.
                if (reintentosCortos)
                    npgsql.EnableRetryOnFailure(2, TimeSpan.FromMilliseconds(1), errorCodesToAdd: null);
                else
                    npgsql.EnableRetryOnFailure();
            })
            .AddInterceptors([
                .. delante,
                new TenantSelladoInterceptor(tenantActual),
                // El interceptor que faltaba: sin él, app.tenant_id nunca se
                // fija y RLS nunca actúa — ver el doc-comment de la clase.
                // Sin sesión privilegiada ni usuario (proceso de fondo), igual
                // que ProcesadorAnalisisDocumentoHostedService en producción.
                new TenantRlsConnectionInterceptor(
                    tenantActual, new ClienteActivoSeleccionadoAusente(), new CurrentUserServiceFalso(), BaseDatosPostgresDePruebas.FirmanteContextoRls)])
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class ClienteActivoSeleccionadoAusente : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    [Fact]
    public async Task ReclamarSiguientePendienteAsync_lo_marca_procesando_y_respeta_el_ambito_de_tenant()
    {
        Guid documentoId = Guid.NewGuid();

        await using (var contexto = CrearContexto(_tenantA))
        {
            var repositorio = new TrabajoAnalisisDocumentoRepository(contexto);
            repositorio.Agregar(new TrabajoAnalisisDocumento(documentoId, null, TipoAnalisisDocumento.VerificacionIa));
            await contexto.SaveChangesAsync();
        }

        await using var contextoB = CrearContexto(_tenantB);
        (await new TrabajoAnalisisDocumentoRepository(contextoB).ReclamarSiguientePendienteAsync())
            .Should().BeNull("el único trabajo pendiente pertenece al tenant A");

        await using var contextoA = CrearContexto(_tenantA);
        var reclamado = await new TrabajoAnalisisDocumentoRepository(contextoA).ReclamarSiguientePendienteAsync();

        reclamado.Should().NotBeNull();
        reclamado!.DocumentoId.Should().Be(documentoId);
        reclamado.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Procesando);
    }

    /// <summary>
    /// Aísla RLS del filtro global de EF (revisión de Codex, 2026-09-18, § 10 de
    /// la PR): el test de arriba conecta como <c>cae_app_runtime</c>, pero
    /// consulta a través de <c>TrabajosAnalisisDocumento</c>, que conserva
    /// <c>HasQueryFilter</c>. Con las dos capas activas, un tenant B que no ve
    /// nada podría deberse solo al filtro de EF y decir cero sobre si
    /// PostgreSQL está aplicando la política — exactamente la confusión de
    /// capas que este archivo tenía antes del fix (ver el doc-comment de la
    /// clase). <c>IgnoreQueryFilters()</c> quita la capa de EF; lo único que
    /// puede seguir ocultando la fila del tenant A es RLS.
    /// </summary>
    [Fact]
    public async Task ReclamarSiguientePendienteAsync_bajo_IgnoreQueryFilters_RLS_sigue_ocultando_el_tenant_ajeno()
    {
        await using (var contexto = CrearContexto(_tenantA))
        {
            var repositorio = new TrabajoAnalisisDocumentoRepository(contexto);
            repositorio.Agregar(new TrabajoAnalisisDocumento(Guid.NewGuid(), null, TipoAnalisisDocumento.VerificacionIa));
            await contexto.SaveChangesAsync();
        }

        await using var contextoB = CrearContexto(_tenantB);
        var vistosSinFiltroDeEf = await contextoB.TrabajosAnalisisDocumento
            .IgnoreQueryFilters()
            .Where(t => t.Estado == EstadoTrabajoAnalisisDocumento.Pendiente)
            .ToListAsync();

        vistosSinFiltroDeEf.Should().BeEmpty(
            "sin el filtro de EF, lo único que puede seguir ocultando la fila del tenant A es RLS: " +
            "si esta aserción fallara con la anterior en verde, el aislamiento real sería el de EF, no el de PostgreSQL");
    }

    /// <summary>Uno que se aplaza y vuelve cada poco no puede pasar siempre por delante de los que esperan su primera vez.</summary>
    [Fact]
    public async Task ReclamarSiguientePendienteAsync_pone_un_aplazado_que_ya_vencio_detras_de_quien_esperaba_antes()
    {
        var aplazado = new TrabajoAnalisisDocumento(Guid.NewGuid(), null, TipoAnalisisDocumento.VerificacionIa);
        aplazado.MarcarEnProceso();
        aplazado.Aplazar(DateTime.UtcNow.AddMilliseconds(500));
        var posterior = new TrabajoAnalisisDocumento(Guid.NewGuid(), null, TipoAnalisisDocumento.VerificacionIa);
        posterior.CreadoEnUtc.Should().BeOnOrAfter(aplazado.CreadoEnUtc);
        await using (var contexto = CrearContexto(_tenantA))
        {
            var repositorio = new TrabajoAnalisisDocumentoRepository(contexto);
            repositorio.Agregar(aplazado);
            repositorio.Agregar(posterior);
            await contexto.SaveChangesAsync();
        }
        await Task.Delay(700);

        await using var contexto2 = CrearContexto(_tenantA);
        var reclamos = new TrabajoAnalisisDocumentoRepository(contexto2);

        (await reclamos.ReclamarSiguientePendienteAsync())!.Id.Should().Be(posterior.Id);
        (await reclamos.ReclamarSiguientePendienteAsync())!.Id.Should().Be(aplazado.Id);
    }

    [Fact]
    public async Task ReclamarSiguientePendienteAsync_no_reclama_uno_todavia_en_backoff()
    {
        await using (var contexto = CrearContexto(_tenantA))
        {
            var trabajo = new TrabajoAnalisisDocumento(Guid.NewGuid(), null, TipoAnalisisDocumento.VerificacionIa);
            trabajo.RegistrarFallo("fallo transitorio simulado");
            new TrabajoAnalisisDocumentoRepository(contexto).Agregar(trabajo);
            await contexto.SaveChangesAsync();
        }

        await using var contexto2 = CrearContexto(_tenantA);
        var reclamado = await new TrabajoAnalisisDocumentoRepository(contexto2).ReclamarSiguientePendienteAsync();

        reclamado.Should().BeNull("SiguienteIntentoEnUtc todavía está en el futuro tras el backoff");
    }

    [Fact]
    public async Task ReclamarSiguientePendienteAsync_salta_una_fila_bloqueada_por_otra_transaccion_en_vez_de_esperar()
    {
        Guid documentoId = Guid.NewGuid();
        Guid trabajoId;
        await using (var contexto = CrearContexto(_tenantA))
        {
            var trabajo = new TrabajoAnalisisDocumento(documentoId, null, TipoAnalisisDocumento.VerificacionIa);
            new TrabajoAnalisisDocumentoRepository(contexto).Agregar(trabajo);
            await contexto.SaveChangesAsync();
            trabajoId = trabajo.Id;
        }

        // Conexión 1: simula el reclamo de una réplica que sigue "en curso" —
        // abre una transacción, bloquea la fila con FOR UPDATE, y NO confirma
        // todavía. Esto reproduce el estado en el que quedaría la fila si
        // ReclamarSiguientePendienteAsync estuviera a mitad de ejecutarse.
        // Sin EnableRetryOnFailure a propósito, a diferencia de CrearContexto:
        // esta conexión solo sostiene el lock desde fuera para la simulación,
        // no ejercita el código de producción bajo prueba (ese es contexto2,
        // más abajo) — abrir la transacción aquí a mano con reintentos
        // activos tropezaría con la misma restricción de
        // NpgsqlRetryingExecutionStrategy que el fix de abajo existe para evitar.
        var tenantActual1 = new TenantActualAmbiental { TenantId = _tenantA };
        await using var contexto1 = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(tenantActual1))
                .Options,
            new EphemeralDataProtectionProvider(), tenantActual1);
        await using var tx1 = await contexto1.Database.BeginTransactionAsync();
        await contexto1.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT * FROM "TrabajosAnalisisDocumento" WHERE "Id" = {trabajoId} FOR UPDATE""");

        // Conexión 2 (físicamente distinta — otro DbContext, otro socket):
        // SKIP LOCKED debe saltar la fila bloqueada por la conexión 1 y no
        // encontrar nada más que reclamar, en vez de bloquearse esperando el
        // lock (que es justo el comportamiento de FOR UPDATE sin SKIP LOCKED).
        await using var contexto2 = CrearContexto(_tenantA);
        var repositorio2 = new TrabajoAnalisisDocumentoRepository(contexto2);

        using var limiteEspera = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var reclamadoMientrasBloqueado = await repositorio2.ReclamarSiguientePendienteAsync(limiteEspera.Token);

        reclamadoMientrasBloqueado.Should().BeNull(
            "SKIP LOCKED debe saltar la fila que la conexión 1 tiene bloqueada, no esperarla ni reclamarla dos veces");

        // Suelta el bloqueo — ahora sí debe poder reclamarse.
        await tx1.RollbackAsync();

        await using var contexto3 = CrearContexto(_tenantA);
        var reclamadoTrasLiberar = await new TrabajoAnalisisDocumentoRepository(contexto3).ReclamarSiguientePendienteAsync();

        reclamadoTrasLiberar.Should().NotBeNull("liberado el lock, el trabajo vuelve a ser reclamable");
        reclamadoTrasLiberar!.DocumentoId.Should().Be(documentoId);
    }

    /// <summary>
    /// El reclamo se confirma y se pierde la respuesta: lo recibe quien lo hizo y puede cerrarlo, sin gastar un intento (aquí
    /// el que quedaba era el último) y sin reclamar además el siguiente. Entre medias, otra réplica solo puede llevarse ese.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReclamarSiguientePendienteAsync_repetido_tras_perder_la_confirmacion_entrega_el_mismo_trabajo(bool hayOtraReplica)
    {
        const int Intentos = TrabajoAnalisisDocumento.MaximoIntentos - 1;
        var id = await SembrarPendienteAsync(Intentos);
        var siguiente = await SembrarPendienteAsync(intentos: 0, minutosDespues: 1);
        Guid? deOtra = null;
        EstadoTrabajoAnalisisDocumento? confirmado = null;
        var confirmacion = new PerdidaDeRespuestaDelCommit(async () =>
        {
            confirmado = (await LeerAsync(id)).Estado;
            if (!hayOtraReplica)
                return;
            await using var otra = CrearContexto(_tenantA);
            deOtra = (await new TrabajoAnalisisDocumentoRepository(otra).ReclamarSiguientePendienteAsync())?.Id;
        });

        await using (var contexto = CrearContexto(_tenantA, delante: confirmacion))
        {
            var trabajo = await new TrabajoAnalisisDocumentoRepository(contexto).ReclamarSiguientePendienteAsync();
            trabajo!.Id.Should().Be(id);
            (trabajo.Estado, trabajo.Intentos).Should().Be((EstadoTrabajoAnalisisDocumento.Procesando, Intentos));

            // Los testigos de concurrencia de lo entregado coinciden con la fila: quien lo reservó lo puede cerrar.
            trabajo.MarcarCompletado();
            await contexto.SaveChangesAsync();
        }

        confirmado.Should().Be(EstadoTrabajoAnalisisDocumento.Procesando, "control: el primer reclamo se confirmó");
        confirmacion.IntentosDeConfirmacion.Should().BeGreaterThanOrEqualTo(2, "control: se repite");
        var guardado = await LeerAsync(id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoTrabajoAnalisisDocumento.Completado, Intentos));
        deOtra.Should().Be(hayOtraReplica ? siguiente : null);
        (await LeerAsync(siguiente)).Estado.Should().Be(
            hayOtraReplica ? EstadoTrabajoAnalisisDocumento.Procesando : EstadoTrabajoAnalisisDocumento.Pendiente);
    }

    /// <summary>
    /// Al repetir el reclamo su plazo ya ha vencido, y otra réplica intenta recuperarlo mientras se renueva: espera la fila,
    /// choca con la marca nueva y no le gasta el último intento a quien lo recibe.
    /// </summary>
    [Fact]
    public async Task ReclamarSiguientePendienteAsync_repetido_con_el_plazo_vencido_lo_renueva_antes_de_entregarlo()
    {
        const int Intentos = TrabajoAnalisisDocumento.MaximoIntentos - 1;
        var umbral = TimeSpan.FromMinutes(15);
        var id = await SembrarPendienteAsync(Intentos);
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var otra = CrearContexto(_tenantA);
        Task? recuperacion = null;
        var confirmaciones = 0;
        var alRenovar = new AntesDeConfirmar(async () =>
        {
            if (++confirmaciones != 2)
                return;
            var estancado = (await new TrabajoAnalisisDocumentoRepository(otra).ObtenerEstancadosAsync(umbral, limite.Token))
                .Should().ContainSingle("control: el reclamo se confirmó y su plazo ha vencido").Subject;
            estancado.RecuperarSiEstancado(umbral, DateTime.UtcNow);
            recuperacion = otra.SaveChangesAsync(limite.Token);
            await using var observador = CrearContextoPropietario(_tenantA);
            while (!recuperacion.IsCompleted && !await observador.Database.SqlQuery<bool>(
                       $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND cardinality(pg_blocking_pids(pid)) > 0) AS \"Value\"")
                       .SingleAsync(limite.Token))
                await Task.Delay(20, limite.Token);
            recuperacion.IsCompleted.Should().BeFalse("control: espera a que se suelte la fila");
        });

        await using (var contexto = CrearContexto(
                         _tenantA, delante: [new ElPrimerGuardadoEsDeHaceUnaHora(), new PerdidaDeRespuestaDelCommit(), alRenovar]))
        {
            var trabajo = await new TrabajoAnalisisDocumentoRepository(contexto).ReclamarSiguientePendienteAsync(limite.Token);
            trabajo!.Id.Should().Be(id);
            trabajo.IniciadoEnUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));
        }

        confirmaciones.Should().Be(2, "control: se repite");
        await FluentActions.Awaiting(() => recuperacion!).Should().ThrowAsync<DbUpdateConcurrencyException>();
        var guardado = await LeerAsync(id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoTrabajoAnalisisDocumento.Procesando, Intentos));
    }

    /// <summary>
    /// Se corta la conexión con la confirmación aún en curso en el servidor: la fila sigue bloqueada y, para los demás, en
    /// Pendiente. Repetir el reclamo espera a ver en qué queda, en vez de darla por ajena, y entrega el trabajo.
    /// </summary>
    [Fact]
    public async Task ReclamarSiguientePendienteAsync_repetido_con_la_confirmacion_en_curso_la_espera_y_entrega_el_trabajo()
    {
        const int Intentos = TrabajoAnalisisDocumento.MaximoIntentos - 1;
        var id = await SembrarPendienteAsync(Intentos);
        using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Un disparador diferido se ejecuta dentro del COMMIT, que no termina hasta que se suelte el cerrojo.
        await using var freno = CrearContextoPropietario(_tenantA);
        await freno.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION frenar_confirmacion() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN PERFORM pg_advisory_xact_lock_shared(850); RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER frenar_confirmacion AFTER UPDATE ON "TrabajosAnalisisDocumento"
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION frenar_confirmacion();
            """, limite.Token);
        await using var cerrojo = await freno.Database.BeginTransactionAsync(limite.Token);
        await freno.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(850)", limite.Token);

        await using var corte = new CorteDeRespuestaDelCommit(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion));
        await using var contexto = CrearContexto(_tenantA, corte.Cadena, delante: [corte]);
        var reclamo = new TrabajoAnalisisDocumentoRepository(contexto).ReclamarSiguientePendienteAsync(limite.Token);

        await using var observador = CrearContextoPropietario(_tenantA);
        List<int> confirmando = [];
        while (!reclamo.IsCompleted && confirmando.Count == 0)
        {
            await Task.Delay(20, limite.Token);
            confirmando = await observador.Database.SqlQuery<int>($"""
                SELECT pid AS "Value" FROM pg_locks
                WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                """).ToListAsync(limite.Token);
        }

        var primero = confirmando.Should().ContainSingle("control: el servidor está confirmando el primer reclamo").Subject;
        corte.CortarSinEsperarRespuesta();

        while (!reclamo.IsCompleted && !await observador.Database.SqlQuery<bool>(
                   $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND {primero} = ANY(pg_blocking_pids(pid))) AS \"Value\"")
                   .SingleAsync(limite.Token))
            await Task.Delay(20, limite.Token);
        reclamo.IsCompleted.Should().BeFalse("espera a que termine la primera confirmación");
        corte.FalloDeTransporte.Should().BeTrue("control: el primer intento perdió la conexión");
        (await LeerAsync(id)).Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente, "control: sigue sin confirmarse");

        await cerrojo.CommitAsync(limite.Token);

        var trabajo = await reclamo;
        trabajo!.Id.Should().Be(id);
        corte.IntentosDeConfirmacion.Should().Be(2, "control: se repite una vez");
        var guardado = await LeerAsync(id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoTrabajoAnalisisDocumento.Procesando, Intentos));
    }

    /// <summary>
    /// Sin respuesta del reclamo, otra réplica lo devuelve y lo reclama con los mismos intentos y, por el desfase de los relojes,
    /// la misma marca de inicio. Solo xmin los distingue: ni se entrega dos veces ni, si el apagado impide repetirlo, se le quita.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReclamarSiguientePendienteAsync_sin_confirmacion_no_quita_el_reclamo_a_otra_replica(bool apagado)
    {
        var id = await SembrarPendienteAsync(intentos: 0);
        (EstadoTrabajoAnalisisDocumento, int, DateTime?)? deOtra = null;
        var confirmacion = new PerdidaDeRespuestaDelCommit(async () =>
        {
            var delPrimero = await LeerAsync(id);
            await using var otra = CrearContexto(_tenantA);
            var enCurso = await otra.TrabajosAnalisisDocumento.SingleAsync(t => t.Id == id);
            enCurso.DevolverAPendienteTrasCancelacion();
            await otra.SaveChangesAsync();
            (await new TrabajoAnalisisDocumentoRepository(otra).ReclamarSiguientePendienteAsync())!.Id.Should().Be(id);
            await otra.TrabajosAnalisisDocumento.Where(t => t.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.IniciadoEnUtc, delPrimero.IniciadoEnUtc));
            deOtra = await LeerAsync(id);
            deOtra.Should().Be(delPrimero, "control: por sus datos, los dos reclamos son iguales");
            if (apagado)
                throw new OperationCanceledException();
        });

        await using (var contexto = CrearContexto(_tenantA, delante: confirmacion))
        {
            var reclamar = () => new TrabajoAnalisisDocumentoRepository(contexto).ReclamarSiguientePendienteAsync();
            if (apagado)
                await reclamar.Should().ThrowAsync<OperationCanceledException>();
            else
                (await reclamar()).Should().BeNull();
        }

        (await LeerAsync(id)).Should().Be(deOtra!.Value);
    }

    /// <summary>
    /// El reclamo falla con el trabajo ya escrito, al confirmar o antes, y la transacción se deshace. El reintento lee la base,
    /// no lo que el primer intento dejó rastreado.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReclamarSiguientePendienteAsync_repetido_tras_fallar_antes_de_confirmar_reclama_el_mismo_trabajo(bool alConfirmar)
    {
        var id = await SembrarPendienteAsync(intentos: 0);
        var confirmaciones = 0;
        var alGuardar = new FallaTrasElPrimerGuardado();
        IInterceptor fallo = alConfirmar
            ? new AntesDeConfirmar(() => ++confirmaciones == 1 ? throw new TimeoutException("No se pudo confirmar.") : Task.CompletedTask)
            : alGuardar;

        await using (var contexto = CrearContexto(_tenantA, delante: fallo))
        {
            (await new TrabajoAnalisisDocumentoRepository(contexto).ReclamarSiguientePendienteAsync())!.Id.Should().Be(id);
            contexto.ChangeTracker.HasChanges().Should().BeFalse();
        }

        (alConfirmar ? confirmaciones : alGuardar.Guardados).Should().Be(2, "control: el primero falla y se repite");
        var guardado = await LeerAsync(id);
        (guardado.Estado, guardado.Intentos).Should().Be((EstadoTrabajoAnalisisDocumento.Procesando, 0));
    }

    /// <summary>El apagado corta la respuesta de un reclamo confirmado: nadie lo va a analizar, así que vuelve a la cola.</summary>
    [Fact]
    public async Task ReclamarSiguientePendienteAsync_cortado_al_confirmar_lo_devuelve_sin_gastar_un_intento()
    {
        const int Intentos = TrabajoAnalisisDocumento.MaximoIntentos - 1;
        var id = await SembrarPendienteAsync(Intentos);
        using var parada = new CancellationTokenSource();
        var confirmacion = new PerdidaDeRespuestaDelCommit(() =>
        {
            parada.Cancel();
            throw new OperationCanceledException(parada.Token);
        });

        await using (var contexto = CrearContexto(_tenantA, delante: confirmacion))
        {
            var reclamar = () => new TrabajoAnalisisDocumentoRepository(contexto).ReclamarSiguientePendienteAsync(parada.Token);
            await reclamar.Should().ThrowAsync<OperationCanceledException>();
        }

        (await LeerAsync(id)).Should().Be((EstadoTrabajoAnalisisDocumento.Pendiente, Intentos, null));
        await using var otra = CrearContexto(_tenantA);
        (await new TrabajoAnalisisDocumentoRepository(otra).ReclamarSiguientePendienteAsync())!.Id.Should().Be(id);
    }

    /// <summary>
    /// Al repetir el reclamo se renueva, y tampoco consta esa confirmación. Llegara o no a guardarse, el trabajo sigue siendo de
    /// quien lo reclamó: lo recibe una vez o, si el apagado impide repetirlo otra vez, vuelve a la cola.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Un_reclamo_cuya_renovacion_tambien_pierde_la_confirmacion_no_se_pierde_ni_gasta_un_intento(bool seGuarda, bool apagado)
    {
        const int Intentos = TrabajoAnalisisDocumento.MaximoIntentos - 1;
        var id = await SembrarPendienteAsync(Intentos);
        Exception alRenovar = apagado ? new OperationCanceledException() : new TimeoutException("Se perdió la confirmación de la renovación.");
        var confirmacion = new SePierdenElReclamoYSuRenovacion(seGuarda, alRenovar);

        await using (var contexto = CrearContexto(_tenantA, reintentosCortos: true, delante: [confirmacion]))
        {
            var reclamar = () => new TrabajoAnalisisDocumentoRepository(contexto).ReclamarSiguientePendienteAsync();
            if (apagado)
            {
                (await reclamar.Should().ThrowAsync<OperationCanceledException>()).Which.Should().BeSameAs(alRenovar);
            }
            else
            {
                var trabajo = await reclamar();
                (trabajo!.Id, trabajo.Intentos).Should().Be((id, Intentos));
                trabajo.MarcarCompletado();
                await contexto.SaveChangesAsync();
            }
        }

        confirmacion.Confirmaciones.Should().BeGreaterThanOrEqualTo(3, "control: el reclamo, su renovación y repetirla o devolverlo");
        var guardado = await LeerAsync(id);
        (guardado.Estado, guardado.Intentos).Should().Be(
            (apagado ? EstadoTrabajoAnalisisDocumento.Pendiente : EstadoTrabajoAnalisisDocumento.Completado, Intentos));
        await using var otra = CrearContexto(_tenantA);
        ((await new TrabajoAnalisisDocumentoRepository(otra).ReclamarSiguientePendienteAsync()) is not null)
            .Should().Be(apagado, "se entrega una sola vez");
    }

    /// <summary>
    /// El reclamo se confirma, pero no hay forma de entregarlo: se agotan los reintentos o el apagado corta la confirmación.
    /// Vuelve a la cola con los mismos intentos, también si a la devolución se le pierde la respuesta, se repita después o no, y
    /// sale el fallo original y no el de la devolución.
    /// </summary>
    /// <param name="apagado">Si el fallo del reclamo es un apagado, que no se reintenta.</param>
    /// <param name="perdidas">Las confirmaciones de la devolución que se pierden.</param>
    /// <param name="transitorias">Si esas pérdidas se reintentan.</param>
    /// <param name="devoluciones">Las veces que se confirma la devolución.</param>
    [Theory]
    [InlineData(false, 0, false, 1)]
    [InlineData(false, 1, true, 2)]
    [InlineData(true, 0, false, 1)]
    [InlineData(true, 1, false, 1)]
    [InlineData(true, 1, true, 2)]
    [InlineData(true, 3, true, 3)]
    public async Task Un_reclamo_confirmado_que_no_se_puede_entregar_vuelve_a_la_cola_sin_gastar_un_intento(
        bool apagado, int perdidas, bool transitorias, int devoluciones)
    {
        // El primer intento y los dos reintentos, salvo que el apagado impida repetirlo.
        var delReclamo = apagado ? 1 : 3;
        const int Intentos = TrabajoAnalisisDocumento.MaximoIntentos - 1;
        var id = await SembrarPendienteAsync(Intentos);
        var fallos = new List<Exception>();
        var confirmacion = new SePierdenConfirmaciones(delReclamo + perdidas, () =>
        {
            var seReintenta = fallos.Count < delReclamo ? !apagado : transitorias;
            fallos.Add(seReintenta ? new TimeoutException("Se perdió la confirmación.") : new OperationCanceledException());
            return fallos[^1];
        });

        await using (var contexto = CrearContexto(_tenantA, reintentosCortos: true, delante: [confirmacion]))
        {
            var reclamar = () => new TrabajoAnalisisDocumentoRepository(contexto).ReclamarSiguientePendienteAsync();
            var original = apagado
                ? (await reclamar.Should().ThrowAsync<OperationCanceledException>()).Which
                : (await reclamar.Should().ThrowAsync<RetryLimitExceededException>()).Which.InnerException;
            original.Should().BeSameAs(fallos[delReclamo - 1], "el último del reclamo, no el de la devolución");
        }

        fallos.Should().HaveCount(delReclamo + perdidas, "control");
        confirmacion.Confirmadas.Should().Be(delReclamo + devoluciones, "control: los intentos del reclamo y los de la devolución");
        (await LeerAsync(id)).Should().Be((EstadoTrabajoAnalisisDocumento.Pendiente, Intentos, null));
        await using var otra = CrearContexto(_tenantA);
        (await new TrabajoAnalisisDocumentoRepository(otra).ReclamarSiguientePendienteAsync())!.Id.Should().Be(id);
    }

    [Fact]
    public async Task ReclamarSiguientePendienteAsync_no_descarta_cambios_ajenos_sin_guardar()
    {
        var id = await SembrarPendienteAsync(intentos: 0);
        await using var contexto = CrearContexto(_tenantA);
        var repositorio = new TrabajoAnalisisDocumentoRepository(contexto);
        repositorio.Agregar(new TrabajoAnalisisDocumento(Guid.NewGuid(), null, TipoAnalisisDocumento.VerificacionIa));

        var reclamar = () => repositorio.ReclamarSiguientePendienteAsync();

        await reclamar.Should().ThrowAsync<InvalidOperationException>();
        contexto.ChangeTracker.HasChanges().Should().BeTrue("lo ajeno sigue pendiente");
        (await LeerAsync(id)).Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
    }

    private async Task<Guid> SembrarPendienteAsync(int intentos, int minutosDespues = 0)
    {
        await using var contexto = CrearContexto(_tenantA);
        var trabajo = new TrabajoAnalisisDocumento(Guid.NewGuid(), null, TipoAnalisisDocumento.VerificacionIa);
        contexto.TrabajosAnalisisDocumento.Add(trabajo);
        await contexto.SaveChangesAsync();
        var creado = DateTime.UtcNow.AddMinutes(minutosDespues - 10);
        await contexto.TrabajosAnalisisDocumento.Where(t => t.Id == trabajo.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Intentos, intentos).SetProperty(t => t.CreadoEnUtc, creado));
        return trabajo.Id;
    }

    private async Task<(EstadoTrabajoAnalisisDocumento Estado, int Intentos, DateTime? IniciadoEnUtc)> LeerAsync(Guid id)
    {
        await using var lectura = CrearContexto(_tenantA);
        var trabajo = await lectura.TrabajosAnalisisDocumento.SingleAsync(t => t.Id == id);
        return (trabajo.Estado, trabajo.Intentos, trabajo.IniciadoEnUtc);
    }

    private sealed class AntesDeConfirmar(Func<Task> aviso) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await aviso();
            return result;
        }
    }

    /// <summary>El primer guardado llega a escribir y falla sin confirmarse.</summary>
    private sealed class FallaTrasElPrimerGuardado : SaveChangesInterceptor
    {
        public int Guardados { get; private set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default) =>
            ++Guardados == 1 ? throw new TimeoutException("Se cortó antes de confirmar.") : ValueTask.FromResult(result);
    }

    /// <summary>Se pierde la respuesta de las primeras confirmaciones, cada una con el fallo que se le dé.</summary>
    private sealed class SePierdenConfirmaciones(int cuantas, Func<Exception> fallo) : DbTransactionInterceptor
    {
        public int Confirmadas { get; private set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
            ++Confirmadas <= cuantas ? throw fallo() : Task.CompletedTask;
    }

    /// <summary>
    /// El reclamo se confirma y se pierde la respuesta. Al repetirlo, su renovación también falla: tras confirmarse o antes de
    /// llegar a la base, y entonces se deshace.
    /// </summary>
    private sealed class SePierdenElReclamoYSuRenovacion(bool seGuardaLaRenovacion, Exception alRenovar) : DbTransactionInterceptor
    {
        public int Confirmaciones { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ++Confirmaciones == 2 && !seGuardaLaRenovacion ? throw alRenovar : ValueTask.FromResult(result);

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Confirmaciones == 1)
                throw new TimeoutException("Se perdió la confirmación del reclamo.");
            return Confirmaciones == 2 ? throw alRenovar : Task.CompletedTask;
        }
    }

    /// <summary>El primer reclamo queda guardado con el plazo ya vencido, como si se retomara mucho después de escribirlo.</summary>
    private sealed class ElPrimerGuardadoEsDeHaceUnaHora : SaveChangesInterceptor
    {
        private bool _guardado;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_guardado)
                eventData.Context!.ChangeTracker.Entries<TrabajoAnalisisDocumento>().Single()
                    .Property(t => t.IniciadoEnUtc).CurrentValue = DateTime.UtcNow.AddHours(-1);
            _guardado = true;
            return ValueTask.FromResult(result);
        }
    }
}
