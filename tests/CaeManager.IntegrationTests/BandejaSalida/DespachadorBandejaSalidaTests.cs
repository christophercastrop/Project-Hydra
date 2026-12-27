using System.Data.Common;
using System.Text.Json.Serialization;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.BandejaSalida;

/// <summary>
/// Despachador de la bandeja de salida (IN-41b) sobre <see cref="ArnesDeArranqueRuntime"/>: conecta como
/// <c>cae_app_runtime</c> con contexto firmado, los interceptores reales y <c>EnableRetryOnFailure</c> (por
/// <c>ConfiguracionDeContexto</c>), así que las transacciones del despachador corren dentro de la estrategia de ejecución
/// igual que en producción. Los servicios de la bandeja se componen a mano en <see cref="CrearArnesAsync"/>. X e Y son dos
/// Tenants propietarios. Todo lo que se comprueba se lee como propietario, sin el filtro de EF ni la RLS.
/// </summary>
public class DespachadorBandejaSalidaTests
{
    private static readonly Guid UsuarioDelEfecto = Guid.NewGuid();
    private readonly Tenant _tenantX = new("Tenant propietario X");
    private readonly Tenant _tenantY = new("Tenant propietario Y");
    private readonly RelojMovible _reloj = new(DateTimeOffset.UtcNow);

    [Fact]
    public async Task Una_reentrega_no_repite_el_efecto()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>());
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "reentrega");
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();

        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);
        (await EstadoAsync(arnes, evento)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);

        // Reentrega simulada: el despachador murió antes de cerrar el evento, que vuelve a estar pendiente.
        await ComoPropietarioAsync(arnes,
            """UPDATE "EventosBandejaSalida" SET "Estado" = 0, "DespachadoEnUtc" = NULL, "ReclamadoHastaUtc" = NULL WHERE "Id" = @id""",
            ("id", evento));
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1, "se vuelve a reclamar");

        (await EstadoAsync(arnes, evento)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);
        (await ContarEfectosAsync(arnes)).Should().Be(1, "la marca de procesado impide repetir el efecto");
        (await ContarMarcasAsync(arnes, evento)).Should().Be(1);
    }

    [Fact]
    public async Task Dos_despachos_concurrentes_del_mismo_evento_dejan_un_solo_efecto_y_una_sola_marca()
    {
        var encuentro = new PuntoDeEncuentro(participantes: 2);
        await using var arnes = await CrearArnesAsync(s =>
        {
            s.AddSingleton(encuentro);
            s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContableQueEspera>();
        });
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "concurrente");
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();

        // Sin pasar por el reclamo: los dos ven el evento sin marca, hacen su efecto y esperan al otro antes de guardar.
        // Cada uno abre su scope, su DbContext y su conexión física.
        await Task.WhenAll(
            Task.Run(() => despachador.DespacharEventoAsync(_tenantX.Id, evento, CancellationToken.None)),
            Task.Run(() => despachador.DespacharEventoAsync(_tenantX.Id, evento, CancellationToken.None)));

        encuentro.Llegaron.Should().Be(2, "los dos despachos llegaron a la vez al efecto: si no, el test no mide la carrera");
        (await ContarMarcasAsync(arnes, evento)).Should().Be(1);
        (await ContarEfectosAsync(arnes)).Should().Be(1, "el perdedor choca con la marca única y su efecto se deshace con ella");
        (await EstadoAsync(arnes, evento)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);
    }

    [Fact]
    public async Task Si_otro_despacho_confirma_la_marca_antes_el_choque_del_indice_unico_se_trata_como_ya_procesado()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorQueSeAdelantaConLaMarca>());
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "adelantada");

        (await arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>().DespacharTenantAsync(_tenantX.Id, CancellationToken.None))
            .Should().Be(1);

        // Determinista: la marca del «otro despacho» está confirmada antes del SaveChanges de este, que choca siempre.
        var fila = await FilaAsync(arnes, evento);
        fila.Estado.Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado, "el choque es «ya procesado», no un fallo");
        fila.Intentos.Should().Be(0);
        fila.UltimoError.Should().BeNull();
        (await ContarMarcasAsync(arnes, evento)).Should().Be(1, "solo la del otro despacho");
        (await ContarEfectosAsync(arnes)).Should().Be(0, "el efecto del perdedor se deshizo con su transacción");
    }

    [Fact]
    public async Task Dos_reclamos_concurrentes_con_dos_conexiones_no_reclaman_el_mismo_evento()
    {
        await using var arnes = await CrearArnesAsync(_ => { });
        var eventos = new[]
        {
            await RegistrarAsync(arnes, _tenantX.Id, "r1"), await RegistrarAsync(arnes, _tenantX.Id, "r2"),
            await RegistrarAsync(arnes, _tenantX.Id, "r3"),
        };
        var ahora = _reloj.GetUtcNow().UtcDateTime;
        var pausa = new PausaAntesDeGuardarElReclamo();

        IReadOnlyList<Guid> reclamadosA, reclamadosB;
        bool bTerminoSinEsperarA;
        using (AmbitoTenantExplicito.Establecer(_tenantX.Id))
        using (var ambitoA = arnes.Servicios.CreateScope())
        using (var ambitoB = arnes.Servicios.CreateScope())
        {
            // A: el mismo cableado que el DbContext del arnés más una pausa entre la lectura del lote y su UPDATE. B: el del
            // arnés. Dos DbContext, dos conexiones físicas.
            var opcionesA = new DbContextOptionsBuilder<CaeManagerDbContext>();
            ConfiguracionDeContexto.Aplicar(
                opcionesA, ambitoA.ServiceProvider, BaseDatosPostgresDePruebas.CadenaComoRuntime(arnes.CadenaPropietario));
            opcionesA.AddInterceptors(pausa);
            await using var contextoA = new CaeManagerDbContext(opcionesA.Options,
                ambitoA.ServiceProvider.GetRequiredService<IDataProtectionProvider>(),
                ambitoA.ServiceProvider.GetRequiredService<ITenantActual>());

            var reclamoA = Task.Run(() => DespachadorBandejaSalida.ReclamarLoteAsync(
                contextoA, _tenantX.Id, 50, ahora, DespachadorBandejaSalida.PlazoReclamo, CancellationToken.None));
            var primero = await Task.WhenAny(pausa.EnPausa.Task, reclamoA, Task.Delay(TimeSpan.FromSeconds(10)));
            (primero == pausa.EnPausa.Task).Should().BeTrue("A tiene que haber leído el lote, sin guardarlo, antes de que B empiece");

            var reclamoB = Task.Run(() => DespachadorBandejaSalida.ReclamarLoteAsync(
                ambitoB.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), _tenantX.Id, 50, ahora,
                DespachadorBandejaSalida.PlazoReclamo, CancellationToken.None));
            bTerminoSinEsperarA = await Task.WhenAny(reclamoB, Task.Delay(TimeSpan.FromSeconds(10))) == reclamoB;

            pausa.Soltar.TrySetResult();
            reclamadosA = await reclamoA;
            reclamadosB = await reclamoB;
        }

        bTerminoSinEsperarA.Should().BeTrue("con SKIP LOCKED, B salta las filas que A tiene bloqueadas en vez de esperarlas");
        reclamadosA.Should().BeEquivalentTo(eventos);
        reclamadosB.Should().BeEmpty("sin FOR UPDATE, B leería los tres sin reclamar y los dos los reclamarían");
        reclamadosA.Intersect(reclamadosB).Should().BeEmpty("cada evento lo reclama uno solo");
    }

    [Fact]
    public async Task Un_reclamo_vigente_aparta_el_evento_y_vencido_el_plazo_se_vuelve_a_reclamar()
    {
        await using var arnes = await CrearArnesAsync(_ => { });
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "plazo");

        (await ReclamarComoAsync(arnes, _tenantX.Id)).Should().Equal(evento);

        _reloj.Fijar(_reloj.GetUtcNow() + DespachadorBandejaSalida.PlazoReclamo - TimeSpan.FromSeconds(1));
        (await ReclamarComoAsync(arnes, _tenantX.Id)).Should().BeEmpty("el reclamo sigue vigente");

        _reloj.Fijar(_reloj.GetUtcNow() + TimeSpan.FromSeconds(2));
        (await ReclamarComoAsync(arnes, _tenantX.Id)).Should().Equal(new[] { evento },
            "vencido el plazo, el proceso que lo reclamó se da por muerto y otro lo vuelve a reclamar");
    }

    [Fact]
    public async Task El_despacho_de_un_Tenant_no_reclama_ni_marca_ni_procesa_nada_del_otro()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>());
        var deX = await RegistrarAsync(arnes, _tenantX.Id, "x");
        var deY = await RegistrarAsync(arnes, _tenantY.Id, "y");

        (await arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>().DespacharTenantAsync(_tenantX.Id, CancellationToken.None))
            .Should().Be(1, "solo el de X");

        (await EstadoAsync(arnes, deX)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);
        (await EstadoAsync(arnes, deY)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Pendiente);
        (await EscalarComoPropietarioAsync<bool>(arnes,
            """SELECT "ReclamadoHastaUtc" IS NULL AND "Intentos" = 0 FROM "EventosBandejaSalida" WHERE "Id" = @id""", ("id", deY)))
            .Should().BeTrue("el de Y ni se reclamó ni se intentó");
        (await ContarMarcasAsync(arnes, deY)).Should().Be(0);
        (await EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "NotificacionesUsuario" WHERE "UsuarioDestinatarioId" = @u AND "TenantId" = @t""",
            ("u", UsuarioDelEfecto), ("t", _tenantY.Id)))
            .Should().Be(0, "ningún efecto en Y");
        (await EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "ProcesamientosEventoBandejaSalida" WHERE "TenantId" <> @t""", ("t", _tenantX.Id)))
            .Should().Be(0, "toda marca lleva el Tenant del evento");
    }

    /// <summary>
    /// Mide la consulta del reclamo tal como corre (SQL compuesto por EF con su filtro global, y la RLS debajo): sin ámbito
    /// de Tenant no reclama nada aunque el SQL nombre el Tenant. No separa las dos capas; la RLS sola, sin EF, la mide
    /// <c>BandejaSalidaBajoRuntimeTests.Sin_Tenant_fijado_el_runtime_no_ve_ningun_evento</c>.
    /// </summary>
    [Fact]
    public async Task Sin_ambito_de_Tenant_el_reclamo_compuesto_por_EF_no_reclama_nada()
    {
        await using var arnes = await CrearArnesAsync(_ => { });
        var deX = await RegistrarAsync(arnes, _tenantX.Id, "x");

        using (var ambito = arnes.Servicios.CreateScope())
        {
            var reclamados = await DespachadorBandejaSalida.ReclamarLoteAsync(
                ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), _tenantX.Id, 50, _reloj.GetUtcNow().UtcDateTime,
                DespachadorBandejaSalida.PlazoReclamo, CancellationToken.None);
            reclamados.Should().BeEmpty("sin Tenant fijado, el filtro global de EF deja la consulta compuesta sin filas");
        }

        (await EscalarComoPropietarioAsync<bool>(arnes,
            """SELECT "ReclamadoHastaUtc" IS NULL FROM "EventosBandejaSalida" WHERE "Id" = @id""", ("id", deX)))
            .Should().BeTrue();
    }

    [Fact]
    public async Task Si_falla_el_guardado_del_comando_no_queda_ni_el_cambio_de_dominio_ni_el_evento()
    {
        await using var arnes = await CrearArnesAsync(_ => { });
        await RegistrarAsync(arnes, _tenantX.Id, "repetida");

        // El «comando»: un cambio de dominio y un hecho cuya clave choca con el índice único, en el mismo SaveChanges.
        var cambio = new NotificacionUsuario(UsuarioDelEfecto, "Cambio de dominio", "Del comando que falla");
        var guardar = async () =>
        {
            using var _ = AmbitoTenantExplicito.Establecer(_tenantX.Id);
            using var ambito = arnes.Servicios.CreateScope();
            var dbContext = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            dbContext.NotificacionesUsuario.Add(cambio);
            ambito.ServiceProvider.GetRequiredService<IBandejaSalidaEventos>().Registrar(new HechoDePrueba(Guid.NewGuid(), "repetida"));
            await dbContext.SaveChangesAsync();
        };

        (await guardar.Should().ThrowAsync<DbUpdateException>())
            .Which.InnerException.Should().BeOfType<PostgresException>()
            .Which.ConstraintName.Should().Be("UX_EventosBandejaSalida_Clave");

        (await EscalarComoPropietarioAsync<long>(arnes, """SELECT count(*) FROM "NotificacionesUsuario" WHERE "Id" = @id""", ("id", cambio.Id)))
            .Should().Be(0, "el cambio de dominio se deshizo con el evento");
        (await EscalarComoPropietarioAsync<long>(arnes, """SELECT count(*) FROM "EventosBandejaSalida" WHERE "ClaveIdempotencia" = 'repetida'"""))
            .Should().Be(1, "solo el registrado antes");
    }

    [Fact]
    public async Task Un_suscriptor_que_falla_gasta_intentos_con_espera_hasta_Fallido_sin_repetir_al_que_ya_marco()
    {
        await using var arnes = await CrearArnesAsync(s =>
        {
            s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>();
            s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorQueFalla>();
        });
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "fallo");
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();

        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);

        var tras1 = await FilaAsync(arnes, evento);
        tras1.Estado.Should().Be((short)EstadoEventoBandejaSalidaEsperado.Pendiente);
        tras1.Intentos.Should().Be(1);
        tras1.SiguienteIntentoEnUtc.Should().BeAfter(_reloj.GetUtcNow().UtcDateTime, "espera antes de reintentar");
        tras1.ReclamadoHastaUtc.Should().BeNull("el reclamo se libera");
        tras1.UltimoError.Should().Be($"Suscriptor {SuscriptorQueFalla.NombreEstable}: InvalidOperationException",
            "solo la clasificación: el mensaje de la excepción va al log, no a la fila");
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(0, "en espera no se reclama");

        for (var intento = 2; intento <= 5; intento++)
        {
            _reloj.Fijar((await FilaAsync(arnes, evento)).SiguienteIntentoEnUtc.AddSeconds(1));
            (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);
            (await FilaAsync(arnes, evento)).Intentos.Should().Be(intento);
        }

        var final = await FilaAsync(arnes, evento);
        final.Estado.Should().Be((short)EstadoEventoBandejaSalidaEsperado.Fallido);
        final.DespachadoEnUtc.Should().BeNull();
        (await ContarEfectosAsync(arnes)).Should().Be(1, "el suscriptor que ya marcó no se repite en los reintentos");
        (await EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "ProcesamientosEventoBandejaSalida" WHERE "EventoId" = @id AND "Suscriptor" = @s""",
            ("id", evento), ("s", SuscriptorQueFalla.NombreEstable)))
            .Should().Be(0, "el que falla no deja marca");

        _reloj.Fijar(_reloj.GetUtcNow().AddDays(30));
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(0, "un Fallido no se reclama");
    }

    [Fact]
    public async Task Un_evento_sin_suscriptor_se_aplaza_sin_gastar_intento_y_se_entrega_cuando_alguien_lo_atiende()
    {
        var atendidos = new TiposAtendidos();
        await using var arnes = await CrearArnesAsync(s =>
        {
            s.AddSingleton(atendidos);
            s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorDeTiposAtendidos>();
        });
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "relevo", TipoDeOtraVersion);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();

        // La versión anterior, que no conoce el tipo.
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);

        var aplazado = await FilaAsync(arnes, evento);
        aplazado.Estado.Should().Be((short)EstadoEventoBandejaSalidaEsperado.Pendiente);
        aplazado.Intentos.Should().Be(0);
        aplazado.DespachadoEnUtc.Should().BeNull();
        aplazado.ReclamadoHastaUtc.Should().BeNull();
        aplazado.UltimoError.Should().Be(EventoBandejaSalida.SinSuscriptor);
        aplazado.SiguienteIntentoEnUtc.Should().BeAfter(_reloj.GetUtcNow().UtcDateTime);
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(0, "en espera no da vueltas");

        // La versión nueva.
        atendidos.Tipos.Add(TipoDeOtraVersion);
        _reloj.Fijar(aplazado.SiguienteIntentoEnUtc.AddSeconds(1));
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);

        (await EstadoAsync(arnes, evento)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);
        (await ContarEfectosAsync(arnes)).Should().Be(1);
        (await ContarMarcasAsync(arnes, evento)).Should().Be(1);
    }

    [Fact]
    public async Task Un_evento_que_nadie_atiende_en_el_plazo_acaba_en_Fallido_y_no_en_Despachado()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>());
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "huerfano", TipoDeOtraVersion);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);

        _reloj.Fijar(_reloj.GetUtcNow() + EventoBandejaSalida.PlazoMaximoSinSuscriptor);
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(1);

        var final = await FilaAsync(arnes, evento);
        final.Estado.Should().Be((short)EstadoEventoBandejaSalidaEsperado.Fallido);
        final.DespachadoEnUtc.Should().BeNull();
        final.Intentos.Should().Be(0);
        _reloj.Fijar(_reloj.GetUtcNow().AddDays(30));
        (await despachador.DespacharTenantAsync(_tenantX.Id, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task Los_aplazados_van_detras_y_no_quitan_el_sitio_a_los_que_se_pueden_entregar()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>());
        var aplazados = new[]
        {
            await RegistrarAsync(arnes, _tenantX.Id, "a1", TipoDeOtraVersion),
            await RegistrarAsync(arnes, _tenantX.Id, "a2", TipoDeOtraVersion),
        };
        (await arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>().DespacharTenantAsync(_tenantX.Id, CancellationToken.None))
            .Should().Be(2);

        // Los dos vuelven a estar disponibles y son anteriores al que llega ahora.
        _reloj.Fijar(_reloj.GetUtcNow() + EventoBandejaSalida.EsperaMaximaTrasFallo);
        var entregable = await RegistrarAsync(arnes, _tenantX.Id, "entregable");

        (await ReclamarComoAsync(arnes, _tenantX.Id, maximo: 1)).Should().Equal(new[] { entregable }, "con un solo sitio, pasa delante");
        (await ReclamarComoAsync(arnes, _tenantX.Id)).Should().BeEquivalentTo(aplazados, "y los aplazados ocupan los huecos");
    }

    [Fact]
    public async Task Un_evento_cuya_lectura_lanza_gasta_intento_y_no_aborta_el_resto_del_lote()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorQueNoLeeElVeneno>());
        // El envenenado primero en el orden del reclamo: si su fallo abortara el lote, el sano no se despacharía.
        var envenenado = await RegistrarAsync(arnes, _tenantX.Id, "veneno", SuscriptorQueNoLeeElVeneno.TipoVeneno);
        _reloj.Fijar(_reloj.GetUtcNow() + TimeSpan.FromSeconds(1));
        var sano = await RegistrarAsync(arnes, _tenantX.Id, "sano");

        (await arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>().DespacharTenantAsync(_tenantX.Id, CancellationToken.None))
            .Should().Be(2);

        (await EstadoAsync(arnes, sano)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado);
        (await ContarEfectosAsync(arnes)).Should().Be(1);
        var fila = await FilaAsync(arnes, envenenado);
        fila.Estado.Should().Be((short)EstadoEventoBandejaSalidaEsperado.Pendiente);
        fila.Intentos.Should().Be(1, "un fallo fuera de los suscriptores también gasta intento: no se reintenta sin fin");
        fila.ReclamadoHastaUtc.Should().BeNull();
        fila.UltimoError.Should().Be("Despacho: InvalidOperationException");
    }

    [Fact]
    public async Task Registrar_y_despachar_no_deja_filas_de_auditoria_de_la_bandeja()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>());
        var evento = await RegistrarAsync(arnes, _tenantX.Id, "auditoria");

        (await arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>().DespacharTenantAsync(_tenantX.Id, CancellationToken.None))
            .Should().Be(1);
        (await ContarMarcasAsync(arnes, evento)).Should().Be(1);

        // Control del instrumento: el efecto del suscriptor (una entidad de dominio) sí se audita en este arnés.
        (await ContarAuditoriaAsync(arnes, nameof(NotificacionUsuario))).Should().BeGreaterThan(0);
        (await ContarAuditoriaAsync(arnes, nameof(EventoBandejaSalida))).Should().Be(0,
            "ni el alta, ni el reclamo, ni el despacho del evento van a RegistrosAuditoria (diseño REC-022, D-4)");
        (await ContarAuditoriaAsync(arnes, nameof(ProcesamientoEventoBandejaSalida))).Should().Be(0);
    }

    [Fact]
    public async Task Una_vuelta_del_servicio_de_fondo_despacha_cada_Tenant_y_no_se_para_en_el_que_no_tiene_eventos()
    {
        await using var arnes = await CrearArnesAsync(s => s.AddScoped<ISuscriptorEventoBandejaSalida, SuscriptorContable>());
        var deX = await RegistrarAsync(arnes, _tenantX.Id, "vuelta");

        // La vuelta por Tenant del HostedService, sin la elección de líder ni el temporizador (que no usa).
        var servicio = new DespachadorBandejaSalidaHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), eleccionLider: null!,
            arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>(),
            NullLogger<DespachadorBandejaSalidaHostedService>.Instance);
        await servicio.ProcesarAsync(CancellationToken.None);

        (await EstadoAsync(arnes, deX)).Should().Be((short)EstadoEventoBandejaSalidaEsperado.Despachado,
            "el bucle enumera los Tenants y despacha el de X, vaya antes o después que Y, que no tiene eventos");
        (await ContarEfectosAsync(arnes)).Should().Be(1);
        (await EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "EventosBandejaSalida" WHERE "TenantId" = @t""", ("t", _tenantY.Id)))
            .Should().Be(0, "Y sigue sin eventos: la vuelta no le crea nada");
    }

    // ── Arnés ────────────────────────────────────────────────────────────────

    private async Task<ArnesDeArranqueRuntime> CrearArnesAsync(Action<IServiceCollection> suscriptores)
    {
        var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: s =>
        {
            // Composición a mano que copia los registros de la bandeja de InfrastructureServiceCollectionExtensions (sin el
            // HostedService) y añade un reloj que el test mueve. No ejecuta aquel registro: si cambia, esto no se entera.
            s.AddSingleton<TimeProvider>(_reloj);
            s.AddScoped<IBandejaSalidaEventos, BandejaSalidaEventos>();
            s.AddSingleton<DespachadorBandejaSalida>();
            s.AddScoped<ITransaccionDeComando, TransaccionDeComando>();
            suscriptores(s);
        });

        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        propietario.Tenants.AddRange(_tenantX, _tenantY);
        await propietario.SaveChangesAsync();
        return arnes;
    }

    private static async Task<Guid> RegistrarAsync(ArnesDeArranqueRuntime arnes, Guid tenantId, string clave, string tipo = HechoDePrueba.TipoPorDefecto)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        using var ambito = arnes.Servicios.CreateScope();
        var agregado = Guid.NewGuid();
        ambito.ServiceProvider.GetRequiredService<IBandejaSalidaEventos>().Registrar(new HechoDePrueba(agregado, clave, tipo));
        await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().SaveChangesAsync();

        return await EscalarComoPropietarioAsync<Guid>(arnes,
            """SELECT "Id" FROM "EventosBandejaSalida" WHERE "AgregadoId" = @a AND "TenantId" = @t""", ("a", agregado), ("t", tenantId));
    }

    private async Task<IReadOnlyList<Guid>> ReclamarComoAsync(ArnesDeArranqueRuntime arnes, Guid tenantId, int maximo = 50)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        using var ambito = arnes.Servicios.CreateScope();
        return await DespachadorBandejaSalida.ReclamarLoteAsync(
            ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), tenantId, maximo, _reloj.GetUtcNow().UtcDateTime,
            DespachadorBandejaSalida.PlazoReclamo, CancellationToken.None);
    }

    private static Task<short> EstadoAsync(ArnesDeArranqueRuntime arnes, Guid evento) =>
        EscalarComoPropietarioAsync<short>(arnes, """SELECT "Estado" FROM "EventosBandejaSalida" WHERE "Id" = @id""", ("id", evento));

    private static Task<long> ContarEfectosAsync(ArnesDeArranqueRuntime arnes) =>
        EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "NotificacionesUsuario" WHERE "UsuarioDestinatarioId" = @u""", ("u", UsuarioDelEfecto));

    private static Task<long> ContarMarcasAsync(ArnesDeArranqueRuntime arnes, Guid evento) =>
        EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "ProcesamientosEventoBandejaSalida" WHERE "EventoId" = @id""", ("id", evento));

    private static Task<long> ContarAuditoriaAsync(ArnesDeArranqueRuntime arnes, string entidadTipo) =>
        EscalarComoPropietarioAsync<long>(arnes,
            """SELECT count(*) FROM "RegistrosAuditoria" WHERE "EntidadTipo" = @e""", ("e", entidadTipo));

    private static async Task<(short Estado, int Intentos, DateTime SiguienteIntentoEnUtc, DateTime? ReclamadoHastaUtc,
        DateTime? DespachadoEnUtc, string? UltimoError)> FilaAsync(ArnesDeArranqueRuntime arnes, Guid evento)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT "Estado", "Intentos", "SiguienteIntentoEnUtc", "ReclamadoHastaUtc", "DespachadoEnUtc", "UltimoError"
            FROM "EventosBandejaSalida" WHERE "Id" = @id
            """, conexion);
        orden.Parameters.AddWithValue("id", evento);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        return (lector.GetInt16(0), lector.GetInt32(1), lector.GetDateTime(2),
            lector.IsDBNull(3) ? null : lector.GetDateTime(3),
            lector.IsDBNull(4) ? null : lector.GetDateTime(4),
            lector.IsDBNull(5) ? null : lector.GetString(5));
    }

    private static async Task<T> EscalarComoPropietarioAsync<T>(ArnesDeArranqueRuntime arnes, string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(sql, conexion);
        foreach (var (nombre, valor) in parametros)
            orden.Parameters.AddWithValue(nombre, valor);
        return (T)(await orden.ExecuteScalarAsync())!;
    }

    private static async Task ComoPropietarioAsync(ArnesDeArranqueRuntime arnes, string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(sql, conexion);
        foreach (var (nombre, valor) in parametros)
            orden.Parameters.AddWithValue(nombre, valor);
        (await orden.ExecuteNonQueryAsync()).Should().Be(1);
    }

    // ── Dobles ───────────────────────────────────────────────────────────────

    /// <summary>Valores congelados de EstadoEventoBandejaSalida, escritos aquí para que el test no se mueva si el enum cambia.</summary>
    private enum EstadoEventoBandejaSalidaEsperado : short
    {
        Pendiente = 0,
        Despachado = 1,
        Fallido = 2,
    }

    private sealed record HechoDePrueba(
        Guid Agregado,
        [property: JsonIgnore] string Clave,
        [property: JsonIgnore] string TipoHecho = HechoDePrueba.TipoPorDefecto) : IEventoDominio
    {
        public const string TipoPorDefecto = "Pruebas.Hecho";

        [JsonIgnore] public string Tipo => TipoHecho;
        [JsonIgnore] public short VersionEsquema => 1;
        [JsonIgnore] public Guid AgregadoId => Agregado;
        [JsonIgnore] public string ClaveIdempotencia => Clave;
    }

    /// <summary>Efecto contable y sin idempotencia propia: una notificación por llamada. Solo la marca lo protege.</summary>
    private class SuscriptorContable(CaeManagerDbContext dbContext, TimeProvider reloj) : ISuscriptorEventoBandejaSalida
    {
        public virtual string Nombre => "Pruebas.Contable";

        public virtual bool Atiende(string tipo) => tipo == HechoDePrueba.TipoPorDefecto;

        public virtual Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
        {
            dbContext.NotificacionesUsuario.Add(new NotificacionUsuario(UsuarioDelEfecto, "Efecto", $"Evento {evento.Id}"));
            return Task.FromResult(reloj.GetUtcNow().UtcDateTime);
        }
    }

    private sealed class SuscriptorContableQueEspera(CaeManagerDbContext dbContext, TimeProvider reloj, PuntoDeEncuentro encuentro)
        : SuscriptorContable(dbContext, reloj)
    {
        public override async Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
        {
            var procesadoEnUtc = await base.ProcesarAsync(evento, cancellationToken);
            await encuentro.EsperarAsync();
            return procesadoEnUtc;
        }
    }

    /// <summary>
    /// Hace su efecto y, antes de que el despachador guarde, el «otro despacho» confirma la marca del mismo evento y
    /// suscriptor desde su propio scope, su DbContext y su conexión. El SaveChanges del despachador choca siempre.
    /// </summary>
    private sealed class SuscriptorQueSeAdelantaConLaMarca(CaeManagerDbContext dbContext, TimeProvider reloj, IServiceScopeFactory ambitoFactory)
        : SuscriptorContable(dbContext, reloj)
    {
        public override async Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
        {
            var procesadoEnUtc = await base.ProcesarAsync(evento, cancellationToken);

            using var otro = ambitoFactory.CreateScope();
            var dbContextDelOtro = otro.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            dbContextDelOtro.ProcesamientosEventoBandejaSalida.Add(
                ProcesamientoEventoBandejaSalida.Registrar(evento.Id, Nombre, DateTime.UtcNow));
            await dbContextDelOtro.SaveChangesAsync(cancellationToken);
            return procesadoEnUtc;
        }
    }

    private const string TipoDeOtraVersion = "Pruebas.DeOtraVersion";

    /// <summary>Tipos que atiende <see cref="SuscriptorDeTiposAtendidos"/>; el test los cambia para simular un relevo.</summary>
    private sealed class TiposAtendidos
    {
        public HashSet<string> Tipos { get; } = [];
    }

    private sealed class SuscriptorDeTiposAtendidos(CaeManagerDbContext dbContext, TimeProvider reloj, TiposAtendidos atendidos)
        : SuscriptorContable(dbContext, reloj)
    {
        public override bool Atiende(string tipo) => atendidos.Tipos.Contains(tipo);
    }

    /// <summary>Lanza al decidir si atiende un tipo concreto: un fallo en la lectura del evento, antes de los suscriptores.</summary>
    private sealed class SuscriptorQueNoLeeElVeneno(CaeManagerDbContext dbContext, TimeProvider reloj) : SuscriptorContable(dbContext, reloj)
    {
        public const string TipoVeneno = "Pruebas.Veneno";

        public override bool Atiende(string tipo) =>
            tipo == TipoVeneno ? throw new InvalidOperationException("Fallo provocado por el test.") : base.Atiende(tipo);
    }

    private sealed class SuscriptorQueFalla : ISuscriptorEventoBandejaSalida
    {
        public const string NombreEstable = "Pruebas.QueFalla";

        public string Nombre => NombreEstable;

        public bool Atiende(string tipo) => tipo == HechoDePrueba.TipoPorDefecto;

        public Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Fallo provocado por el test.");
    }

    /// <summary>
    /// Detiene el primer UPDATE de <c>EventosBandejaSalida</c> (el guardado del reclamo, con el lote ya leído y, con
    /// <c>FOR UPDATE</c>, bloqueado) hasta que el test lo suelte, o 10 s.
    /// </summary>
    private sealed class PausaAntesDeGuardarElReclamo : DbCommandInterceptor
    {
        private int _usada;

        public TaskCompletionSource EnPausa { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Soltar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await PausarSiEsElGuardadoAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await PausarSiEsElGuardadoAsync(command);
            return result;
        }

        private async Task PausarSiEsElGuardadoAsync(DbCommand orden)
        {
            if (!orden.CommandText.Contains("UPDATE \"EventosBandejaSalida\"", StringComparison.Ordinal)) return;
            if (Interlocked.Exchange(ref _usada, 1) == 1) return;

            EnPausa.TrySetResult();
            await Task.WhenAny(Soltar.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    /// <summary>Deja pasar cuando han llegado todos los participantes, o a los 10 s (y entonces el test lo detecta).</summary>
    private sealed class PuntoDeEncuentro(int participantes)
    {
        private readonly TaskCompletionSource _todos = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _llegados;

        public int Llegaron => Volatile.Read(ref _llegados);

        public async Task EsperarAsync()
        {
            if (Interlocked.Increment(ref _llegados) >= participantes)
                _todos.TrySetResult();
            await Task.WhenAny(_todos.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    private sealed class RelojMovible(DateTimeOffset inicio) : TimeProvider
    {
        private DateTimeOffset _ahora = inicio;

        public override DateTimeOffset GetUtcNow() => _ahora;

        public void Fijar(DateTime utc) => _ahora = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

        public void Fijar(DateTimeOffset momento) => _ahora = momento;
    }
}
