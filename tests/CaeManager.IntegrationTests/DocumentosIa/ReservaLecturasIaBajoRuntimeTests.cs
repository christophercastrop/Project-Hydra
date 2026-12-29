using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.DocumentosIa;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.DocumentosIa;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.DocumentosIa;

/// <summary>
/// Los dos topes de lecturas con IA contra PostgreSQL y conectados como <c>cae_app_runtime</c>: con varias peticiones a la vez
/// no pasa ninguna de más, cada Tenant propietario cuenta solo las suyas y lo de hace más de 24 horas deja de contar.
/// </summary>
public class ReservaLecturasIaBajoRuntimeTests
{
    private const int Tope = 6;
    private const int ALaVez = 8;

    [Fact]
    public async Task Varias_peticiones_a_la_vez_no_pasan_del_tope_del_Tenant_ni_gastan_el_de_otro()
    {
        await using var arnes = await CrearArnesAsync();
        var (tenant, otro) = (await CrearTenantAsync(arnes), await CrearTenantAsync(arnes));

        var resultados = await Task.WhenAll(Enumerable.Range(0, ALaVez).Select(_ => ReservarAsync(arnes, tenant, Guid.NewGuid())));

        resultados.Count(r => r.EsExitoso).Should().Be(Tope);
        resultados.Where(r => r.EsFallido).Should().OnlyContain(r => r.Error.Codigo == LimitesLecturasIa.CodigoTenant);
        (await ContarFilasAsync(arnes, tenant)).Should().Be(Tope);
        (await ReservarAsync(arnes, otro, Guid.NewGuid())).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Varias_peticiones_a_la_vez_no_pasan_del_limite_del_Documento_y_los_demas_Documentos_siguen()
    {
        await using var arnes = await CrearArnesAsync();
        var tenant = await CrearTenantAsync(arnes);
        var documentoId = Guid.NewGuid();

        var resultados = await Task.WhenAll(Enumerable.Range(0, ALaVez).Select(_ => ReservarAsync(arnes, tenant, documentoId)));

        resultados.Count(r => r.EsExitoso).Should().Be(LimitesLecturasIaOptions.MaximoPorDocumento);
        resultados.Where(r => r.EsFallido).Should().OnlyContain(r => r.Error.Codigo == LimitesLecturasIa.CodigoDocumento);
        (await LimiteDelDocumentoAsync(arnes, tenant, documentoId))!.Codigo.Should().Be(LimitesLecturasIa.CodigoDocumento);
        (await LimiteDelDocumentoAsync(arnes, tenant, Guid.NewGuid())).Should().BeNull();
        (await ReservarAsync(arnes, tenant, Guid.NewGuid())).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Pasadas_24_horas_y_sin_cobro_dejan_de_contar()
    {
        await using var arnes = await CrearArnesAsync();
        var tenant = await CrearTenantAsync(arnes);
        var documentoId = Guid.NewGuid();
        var reservas = new List<Guid>();
        for (var i = 0; i < LimitesLecturasIaOptions.MaximoPorDocumento; i++)
            reservas.Add((await ReservarAsync(arnes, tenant, documentoId)).Valor);
        (await ReservarAsync(arnes, tenant, documentoId)).EsFallido.Should().BeTrue("control: el Documento agotó las suyas");

        await EnTenantAsync(arnes, tenant, r => r.CompletarAsync(
            reservas[0], new DesenlaceLecturaIa(AuditoriaExtraccionIa.ProveedorNinguno, 10, null, 0m, ProveedoresInvocados: "anthropic")));
        (await ReservarAsync(arnes, tenant, documentoId)).EsExitoso.Should().BeTrue("una de las cuatro consta que no se cobró");
        (await ReservarAsync(arnes, tenant, documentoId)).EsFallido.Should().BeTrue();

        await EnvejecerAsync(arnes, tenant, TimeSpan.FromHours(23));
        (await ReservarAsync(arnes, tenant, documentoId)).EsFallido.Should().BeTrue();
        await EnvejecerAsync(arnes, tenant, TimeSpan.FromHours(2));
        (await ReservarAsync(arnes, tenant, documentoId)).EsExitoso.Should().BeTrue();
    }

    /// <summary>La que espera turno cuenta 24 horas desde que se le concede: contarlas desde antes dejaría caber una de más.</summary>
    [Fact]
    public async Task La_ventana_empieza_al_conceder_la_lectura_y_no_al_pedirla()
    {
        await using var arnes = await CrearArnesAsync();
        var tenant = await CrearTenantAsync(arnes);
        await using var fuente = NpgsqlDataSource.Create(arnes.CadenaPropietario);
        await using var otra = await fuente.OpenConnectionAsync();
        await using var transaccion = await otra.BeginTransactionAsync();
        await using (var candado = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", otra, transaccion))
        {
            candado.Parameters.AddWithValue($"app.lecturas_ia:{tenant}");
            await candado.ExecuteNonQueryAsync();
        }

        var pedida = Task.Run(() => ReservarAsync(arnes, tenant, Guid.NewGuid()));
        await using (var espera = fuente.CreateCommand(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())"))
            for (var intento = 0; (long)(await espera.ExecuteScalarAsync())! == 0; intento++)
            {
                intento.Should().BeLessThan(300, "la reserva tiene que quedar esperando el candado");
                await Task.Delay(100);
            }
        await Task.Delay(50);
        var concedidaDesde = DateTime.UtcNow;
        await transaccion.CommitAsync();
        var reserva = (await pedida).Valor;

        using var _ = AmbitoTenantExplicito.Establecer(tenant);
        using var ambito = arnes.Servicios.CreateScope();
        // PostgreSQL guarda microsegundos.
        (await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().AuditoriasExtraccionIa.AsNoTracking().SingleAsync(a => a.Id == reserva))
            .CreadaEnUtc.Should().BeOnOrAfter(concedidaDesde.AddMilliseconds(-1));
    }

    /// <summary>Agotado el tope del Tenant, un listado se puede volver a pedir: puede leerlo el parser local o esperar su turno.</summary>
    [Fact]
    public async Task El_limite_del_Documento_no_incluye_el_del_Tenant()
    {
        await using var arnes = await CrearArnesAsync();
        var tenant = await CrearTenantAsync(arnes);
        var documentoId = Guid.NewGuid();
        (await EnTenantAsync(arnes, tenant, r => r.ReservarAsync(Hash, AuditoriaExtraccionIa.TipoListadoDePersonal, documentoId)))
            .EsExitoso.Should().BeTrue("ya necesitó la IA una vez");
        for (var i = 1; i < Tope; i++)
            (await ReservarAsync(arnes, tenant, Guid.NewGuid())).EsExitoso.Should().BeTrue();
        (await ReservarAsync(arnes, tenant, documentoId)).Error.Codigo.Should().Be(LimitesLecturasIa.CodigoTenant, "control");

        (await LimiteDelDocumentoAsync(arnes, tenant, documentoId)).Should().BeNull();
    }

    /// <summary>Lo que se mira antes de leer el PDF dice lo mismo que dirá la reserva, y no ocupa ninguna lectura.</summary>
    [Fact]
    public async Task Comprobar_el_cupo_dice_lo_mismo_que_la_reserva_y_no_gasta()
    {
        await using var arnes = await CrearArnesAsync();
        var tenant = await CrearTenantAsync(arnes);
        var documentoId = Guid.NewGuid();
        for (var i = 0; i < LimitesLecturasIaOptions.MaximoPorDocumento; i++)
        {
            (await ComprobarCupoAsync(arnes, tenant, documentoId)).EsExitoso.Should().BeTrue();
            (await ReservarAsync(arnes, tenant, documentoId)).EsExitoso.Should().BeTrue();
        }
        (await ContarFilasAsync(arnes, tenant)).Should().Be(LimitesLecturasIaOptions.MaximoPorDocumento);

        (await ComprobarCupoAsync(arnes, tenant, documentoId)).Error.Codigo.Should().Be(LimitesLecturasIa.CodigoDocumento);
        (await ComprobarCupoAsync(arnes, tenant, Guid.NewGuid())).EsExitoso.Should().BeTrue();

        for (var i = LimitesLecturasIaOptions.MaximoPorDocumento; i < Tope; i++)
            (await ReservarAsync(arnes, tenant, Guid.NewGuid())).EsExitoso.Should().BeTrue();
        (await ComprobarCupoAsync(arnes, tenant, Guid.NewGuid())).Error.Codigo.Should().Be(LimitesLecturasIa.CodigoTenant);
    }

    /// <summary>Un adjunto o un archivo antes del alta no tiene Documento: se cuenta por su contenido.</summary>
    [Fact]
    public async Task Sin_Documento_el_limite_es_por_archivo()
    {
        await using var arnes = await CrearArnesAsync();
        var tenant = await CrearTenantAsync(arnes);
        for (var i = 0; i < LimitesLecturasIaOptions.MaximoPorDocumento; i++)
            (await ReservarAsync(arnes, tenant, null)).EsExitoso.Should().BeTrue();

        (await ReservarAsync(arnes, tenant, null)).Error.Codigo.Should().Be(LimitesLecturasIa.CodigoDocumento);
        (await EnTenantAsync(arnes, tenant, r => r.ReservarAsync(new string('b', AuditoriaExtraccionIa.LongitudHash), "Formación", null)))
            .EsExitoso.Should().BeTrue("es otro archivo");
        (await ReservarAsync(arnes, tenant, Guid.NewGuid())).EsExitoso.Should().BeTrue("el Documento que nace de él cuenta aparte");
    }

    /// <summary>El extractor de personal la cierra por el puerto; el router, desde su propio contexto y con lo demás que guarda.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completar_cierra_la_misma_fila_con_su_coste(bool desdeElContextoDelRouter)
    {
        await using var arnes = await CrearArnesAsync();
        var tenant = await CrearTenantAsync(arnes);
        var reserva = (await ReservarAsync(arnes, tenant, Guid.NewGuid())).Valor;

        var desenlace = new DesenlaceLecturaIa("anthropic", 900, null, 0.012m, ModeloExacto: "modelo", ProveedoresInvocados: "anthropic");

        using var _ = AmbitoTenantExplicito.Establecer(tenant);
        using var ambito = arnes.Servicios.CreateScope();
        if (desdeElContextoDelRouter)
        {
            (await ambito.ServiceProvider.GetRequiredService<IAuditoriaExtraccionIaRepository>().ObtenerPorIdAsync(reserva))!.Completar(desenlace);
            await ambito.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
        }
        else
        {
            await ambito.ServiceProvider.GetRequiredService<IReservaLecturasIa>().CompletarAsync(reserva, desenlace);
        }

        var fila = await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().AuditoriasExtraccionIa.AsNoTracking().SingleAsync();
        fila.Id.Should().Be(reserva);
        fila.TenantId.Should().Be(tenant);
        fila.ProveedorCodigo.Should().Be("anthropic");
        fila.CosteEstimado.Should().Be(0.012m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completar_cierra_en_el_Tenant_de_la_reserva_aunque_ya_no_sea_el_de_la_sesion(bool conOtroTenant)
    {
        await using var arnes = await CrearArnesAsync();
        var tenant = await CrearTenantAsync(arnes);
        var otro = await CrearTenantAsync(arnes);
        using var ambito = arnes.Servicios.CreateScope();
        var reservas = ambito.ServiceProvider.GetRequiredService<IReservaLecturasIa>();
        Guid reserva;
        using (AmbitoTenantExplicito.Establecer(tenant))
            reserva = (await reservas.ReservarAsync(Hash, "Formación", Guid.NewGuid())).Valor;

        using (conOtroTenant ? AmbitoTenantExplicito.Establecer(otro) : null)
            await reservas.CompletarAsync(reserva, new DesenlaceLecturaIa("anthropic", 900, null, 0.012m));

        using var _ = AmbitoTenantExplicito.Establecer(tenant);
        using var lectura = arnes.Servicios.CreateScope();
        var fila = await lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>()
            .AuditoriasExtraccionIa.AsNoTracking().SingleAsync();
        fila.TenantId.Should().Be(tenant);
        fila.CosteEstimado.Should().Be(0.012m);
    }

    [Fact]
    public async Task Dos_reservas_intercaladas_de_distintos_Tenants_beneficiarios_se_cierran_cada_una_en_el_suyo()
    {
        await using var arnes = await CrearArnesAsync();
        var primero = await CrearTenantAsync(arnes);
        var segundo = await CrearTenantAsync(arnes);
        using var ambito = arnes.Servicios.CreateScope();
        var reservas = ambito.ServiceProvider.GetRequiredService<IReservaLecturasIa>();
        Guid delPrimero, delSegundo;
        using (AmbitoTenantExplicito.Establecer(primero))
            delPrimero = (await reservas.ReservarAsync(Hash, "Formación", Guid.NewGuid())).Valor;
        using (AmbitoTenantExplicito.Establecer(segundo))
        {
            delSegundo = (await reservas.ReservarAsync(Hash, "Formación", Guid.NewGuid())).Valor;
            await reservas.CompletarAsync(delPrimero, new DesenlaceLecturaIa("anthropic", 900, null, 0.011m));
        }

        using (AmbitoTenantExplicito.Establecer(primero))
            await reservas.CompletarAsync(delSegundo, new DesenlaceLecturaIa("anthropic", 900, null, 0.022m));

        foreach (var (tenant, reserva, coste) in new[] { (primero, delPrimero, 0.011m), (segundo, delSegundo, 0.022m) })
        {
            using var _ = AmbitoTenantExplicito.Establecer(tenant);
            using var lectura = arnes.Servicios.CreateScope();
            var fila = await lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>()
                .AuditoriasExtraccionIa.AsNoTracking().SingleAsync();
            fila.Id.Should().Be(reserva);
            fila.TenantId.Should().Be(tenant);
            fila.CosteEstimado.Should().Be(coste);
        }
    }

    [Fact]
    public async Task Sin_Tenant_en_curso_no_se_reserva()
    {
        await using var arnes = await CrearArnesAsync();
        using var ambito = arnes.Servicios.CreateScope();

        await ambito.ServiceProvider.GetRequiredService<IReservaLecturasIa>()
            .Invoking(r => r.ReservarAsync(Hash, "Formación", null)).Should().ThrowAsync<InvalidOperationException>();
    }

    /// <summary>El procesador real: agotado el tope del Tenant, el análisis espera una hora con todos sus intentos.</summary>
    [Fact]
    public async Task Un_analisis_sin_cupo_en_el_Tenant_se_aplaza_sin_gastar_un_intento_ni_avisar()
    {
        await using var arnes = await CrearArnesAsync();
        var tenant = await CrearTenantAsync(arnes);
        using (AmbitoTenantExplicito.Establecer(tenant))
        using (var siembra = arnes.Servicios.CreateScope())
        {
            var contexto = siembra.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            contexto.TrabajosAnalisisDocumento.Add(
                new TrabajoAnalisisDocumento(Guid.NewGuid(), Guid.NewGuid(), TipoAnalisisDocumento.VerificacionIa));
            await contexto.SaveChangesAsync();
        }

        var lider = new LiderDeUnCiclo();
        using (var procesador = new ProcesadorAnalisisDocumentoHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), lider, new AlertaOperativaMuda(),
            TimeProvider.System, NullLogger<ProcesadorAnalisisDocumentoHostedService>.Instance))
        {
            await procesador.StartAsync(CancellationToken.None);
            await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromMinutes(1));
            await procesador.StopAsync(CancellationToken.None);
        }

        using var _ = AmbitoTenantExplicito.Establecer(tenant);
        using var ambito = arnes.Servicios.CreateScope();
        var lectura = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var trabajo = await lectura.TrabajosAnalisisDocumento.AsNoTracking().SingleAsync();
        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Pendiente);
        trabajo.Intentos.Should().Be(0);
        trabajo.UltimoError.Should().BeNull();
        trabajo.SiguienteIntentoEnUtc.Should().BeCloseTo(DateTime.UtcNow.AddHours(1), TimeSpan.FromMinutes(2));
        (await lectura.NotificacionesUsuario.AnyAsync()).Should().BeFalse();
        (await ambito.ServiceProvider.GetRequiredService<ITrabajoAnalisisDocumentoRepository>().ReclamarSiguientePendienteAsync())
            .Should().BeNull("hasta dentro de una hora no se vuelve a intentar");
    }

    private static readonly string Hash = new('a', AuditoriaExtraccionIa.LongitudHash);

    private static Task<ArnesDeArranqueRuntime> CrearArnesAsync() =>
        ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: s =>
        {
            s.AddSingleton(Options.Create(new LimitesLecturasIaOptions { TopeDiarioPorTenant = Tope }));
            s.AddSingleton<AvisosTopeLecturasIa>();
            s.AddScoped<IReservaLecturasIa, ReservaLecturasIa>();
            s.AddScoped<IAuditoriaExtraccionIaRepository, AuditoriaExtraccionIaRepository>();
            s.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<ITrabajoAnalisisDocumentoRepository, TrabajoAnalisisDocumentoRepository>();
            s.AddScoped<INotificacionUsuarioRepository, NotificacionUsuarioRepository>();
            s.AddScoped<IVerificacionIaDocumentoService, VerificacionSinCupo>();
        });

    private static async Task<Guid> CrearTenantAsync(ArnesDeArranqueRuntime arnes)
    {
        var tenant = new Tenant("Tenant propietario de prueba");
        await using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), new SinTenant());
        contexto.Tenants.Add(tenant);
        await contexto.SaveChangesAsync();
        return tenant.Id;
    }

    /// <summary>Cada petición en su propio ámbito y con su conexión, como dos personas o dos procesos.</summary>
    private static async Task<T> EnTenantAsync<T>(ArnesDeArranqueRuntime arnes, Guid tenant, Func<IReservaLecturasIa, Task<T>> operacion)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenant);
        using var ambito = arnes.Servicios.CreateScope();
        return await operacion(ambito.ServiceProvider.GetRequiredService<IReservaLecturasIa>());
    }

    private static Task EnTenantAsync(ArnesDeArranqueRuntime arnes, Guid tenant, Func<IReservaLecturasIa, Task> operacion) =>
        EnTenantAsync(arnes, tenant, async r => { await operacion(r); return true; });

    private static Task<Result<Guid>> ReservarAsync(ArnesDeArranqueRuntime arnes, Guid tenant, Guid? documentoId) =>
        EnTenantAsync(arnes, tenant, r => r.ReservarAsync(Hash, "Formación", documentoId));

    private static Task<Result> ComprobarCupoAsync(ArnesDeArranqueRuntime arnes, Guid tenant, Guid? documentoId) =>
        EnTenantAsync(arnes, tenant, r => r.ComprobarCupoAsync(Hash, documentoId));

    private static Task<Error?> LimiteDelDocumentoAsync(ArnesDeArranqueRuntime arnes, Guid tenant, Guid documentoId) =>
        EnTenantAsync(arnes, tenant, r => r.LimiteDelDocumentoAsync(documentoId));

    private static async Task<long> ContarFilasAsync(ArnesDeArranqueRuntime arnes, Guid tenant)
    {
        await using var fuente = NpgsqlDataSource.Create(arnes.CadenaPropietario);
        await using var comando = fuente.CreateCommand("""SELECT count(*) FROM "AuditoriasExtraccionIa" WHERE "TenantId" = $1""");
        comando.Parameters.AddWithValue(tenant);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private static async Task EnvejecerAsync(ArnesDeArranqueRuntime arnes, Guid tenant, TimeSpan tiempo)
    {
        await using var fuente = NpgsqlDataSource.Create(arnes.CadenaPropietario);
        await using var comando = fuente.CreateCommand(
            """UPDATE "AuditoriasExtraccionIa" SET "CreadaEnUtc" = "CreadaEnUtc" - $2 WHERE "TenantId" = $1""");
        comando.Parameters.AddWithValue(tenant);
        comando.Parameters.AddWithValue(tiempo);
        await comando.ExecuteNonQueryAsync();
    }

    private sealed class SinTenant : ITenantActual
    {
        public Guid? TenantId => null;
    }

    private sealed class VerificacionSinCupo : IVerificacionIaDocumentoService
    {
        public Task<string?> ProcesarDocumentoAsync(EncargoVerificacionIa encargo, CancellationToken cancellationToken = default) =>
            throw new TopeDiarioLecturasIaException("sin cupo");
    }

    private sealed class LiderDeUnCiclo : IEleccionLiderService
    {
        public TaskCompletionSource CicloTerminado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            try
            {
                await trabajo(cancellationToken);
                return true;
            }
            finally
            {
                CicloTerminado.TrySetResult();
            }
        }
    }

    private sealed class AlertaOperativaMuda : IAlertaOperativa
    {
        public void Emitir(string mensaje, NivelAlertaOperativa nivel) { }

        public void CapturarExcepcion(Exception excepcion) { }

        public void DejarMigaDePan(string mensaje) { }

        public IDisposable IniciarAmbitoDeCaptura() => new MemoryStream();
    }
}
