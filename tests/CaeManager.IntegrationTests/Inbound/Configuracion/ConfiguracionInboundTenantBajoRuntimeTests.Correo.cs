using System.Net;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Email;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Caducidades;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Configuracion;

public partial class ConfiguracionInboundTenantBajoRuntimeTests
{
    [Fact]
    public async Task Cada_cuenta_recibe_un_correo_fijo_en_su_idioma_con_enlace_al_Inicio()
    {
        var uno = await CrearGestorCaeAsync(_tceX.Id);
        var dos = await CrearGestorCaeAsync(_tceX.Id);
        var reloj = await PrepararCorreoAsync([uno, dos]);
        await using (var datos = Contexto(_tceX.Id))
        {
            (await datos.Users.SingleAsync(u => u.Id == dos)).Idioma = IdiomaPreferido.Catalan;
            await datos.SaveChangesAsync();
        }

        var correo = new CorreoDePrueba();
        await using var proveedor = ServiciosDeCorreo(reloj, correo);
        using var servicio = ServicioDeAvisos(proveedor, reloj);
        await servicio.ProcesarAsync(CancellationToken.None);
        await servicio.ProcesarAsync(CancellationToken.None);

        correo.Envios.Should().HaveCount(2);
        var castellano = correo.Envios.Single(e => e.Destino == $"{uno:N}@caemanager.local");
        var catalan = correo.Envios.Single(e => e.Destino == $"{dos:N}@caemanager.local");
        castellano.Asunto.Should().Be("Aviso interno de TALVEG");
        catalan.Asunto.Should().Be("Avís intern de TALVEG");
        castellano.Cuerpo.Should().Contain("Inicia sesión en TALVEG para revisar los requerimientos.");
        catalan.Cuerpo.Should().Contain("Inicia sessió a TALVEG per revisar els requeriments.");
        foreach (var envio in correo.Envios)
        {
            envio.Tipo.Should().Be(TipoAvisoCorreo.Informativo);
            envio.ResponderA.Should().BeNull();
            envio.Cuerpo.Should().Contain("href=\"https://ejemplo.test/aplicacion/\"")
                .And.NotContain("texto libre").And.NotContain(envio.Destino)
                .And.NotMatchRegex(@"[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_guarda_cerrada_o_el_correo_sin_configurar_dejan_pendiente_solo_el_correo(bool guardaCerrada)
    {
        var cuenta = await CrearGestorCaeAsync(_tceX.Id);
        var reloj = await PrepararCorreoAsync([cuenta], inicioSesion: true);
        var transporte = new CorreoDePrueba(guardaCerrada ? Result.Exito() :
            Result.Fallo(Error.Crear(SmtpEmailService.CodigoNoConfigurado, "Sin configurar")));
        IEmailService correo = guardaCerrada
            ? new GuardaEnvioEmailService(transporte, Options.Create(new EnvioCorreoOptions()), NullLogger<GuardaEnvioEmailService>.Instance)
            : transporte;
        await using var proveedor = ServiciosDeCorreo(reloj, correo);
        using var servicio = ServicioDeAvisos(proveedor, reloj);
        await servicio.ProcesarAsync(CancellationToken.None);

        transporte.Envios.Should().HaveCount(guardaCerrada ? 0 : 1);
        await using var datos = Contexto(_tceX.Id);
        var entregas = await datos.EntregasAvisoInbound.ToListAsync();
        entregas.Single(e => e.Canal == CanalAvisoInbound.Correo).Estado.Should().Be(EstadoEntregaAvisoInbound.Pendiente);
        entregas.Single(e => e.Canal == CanalAvisoInbound.InicioSesion).Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelar_o_apagar_tras_el_primer_correo_impide_enviar_al_segundo_destinatario(bool cancelar)
    {
        var uno = await CrearGestorCaeAsync(_tceX.Id);
        var dos = await CrearGestorCaeAsync(_tceX.Id);
        var reloj = await PrepararCorreoAsync([uno, dos]);
        using var parada = new CancellationTokenSource();
        var configuracion = new ConfigurationManager { ["Inbound:AvisosInternos:Habilitados"] = "true" };
        var correo = new CorreoDePrueba(trasEnviar: () =>
        {
            if (cancelar)
                parada.Cancel();
            else
                configuracion["Inbound:AvisosInternos:Habilitados"] = "false";
        });
        await using var proveedor = ServiciosDeCorreo(reloj, correo);
        using var servicio = ServicioDeAvisos(proveedor, reloj, configuracion);

        if (cancelar)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => servicio.ProcesarAsync(parada.Token));
        else
            await servicio.ProcesarAsync(parada.Token);
        correo.Envios.Should().ContainSingle();
    }

    [Fact]
    public async Task El_fallo_del_ejecutor_no_frena_las_caducidades_y_se_reintenta_solo_con_linea_vigente()
    {
        var reloj = await PrepararCorreoAsync([await CrearGestorCaeAsync(_tceX.Id)]);
        var intentos = new List<Guid?>();
        var consultasSinLinea = 0;
        await using var proveedor = ServiciosDeCorreo(reloj, new CorreoDePrueba(), s =>
        {
            s.AddScoped<ILineaInboundQueryContext>(sp =>
            {
                if (AmbitoTenantExplicito.TenantIdActual == _tceY.Id)
                    consultasSinLinea++;
                return sp.GetRequiredService<CaeManagerDbContext>();
            });
            s.AddScoped<EjecutorAvisosInternosInbound>(_ =>
            {
                intentos.Add(AmbitoTenantExplicito.TenantIdActual);
                throw new InvalidOperationException("Fallo simulado del ejecutor.");
            });
        });
        using var servicio = ServicioDeAvisos(proveedor, reloj);

        (await servicio.ProcesarAsync(CancellationToken.None)).Should().ContainKey(_tceX.Id);
        var segunda = await servicio.ProcesarAsync(CancellationToken.None);
        segunda.Keys.Should().BeEquivalentTo([TenantSeedData.IdPorDefecto, _tceY.Id]);
        segunda.Values.Should().OnlyContain(r => r == ResultadoEmisionCaducidades.Apagada);
        intentos.Should().Equal(_tceX.Id, _tceX.Id);
        consultasSinLinea.Should().Be(2, "cada ciclo comprueba C-1 apagada una vez y los avisos reutilizan la ausencia de línea");
    }

    [Fact]
    public async Task Si_cambia_el_dia_durante_las_caducidades_los_avisos_esperan_al_ciclo_nuevo()
    {
        var reloj = await PrepararCorreoAsync([await CrearGestorCaeAsync(_tceX.Id)]);
        var hoy = DiaDeNegocio.Hoy(reloj);
        var emisiones = new List<Guid>();
        var alIniciarAvisos = new List<int>();
        await using var proveedor = ServiciosDeCorreo(reloj, new CorreoDePrueba(), servicios =>
        {
            servicios.AddScoped<EmisorCaducidadesInbound>(sp =>
            {
                emisiones.Add(AmbitoTenantExplicito.TenantIdActual!.Value);
                if (emisiones.Count == 2)
                    reloj.Ahora = reloj.Ahora.AddMinutes(2);
                return CrearEmisor(sp, reloj);
            });
            servicios.AddScoped<EjecutorAvisosInternosInbound>(sp =>
            {
                alIniciarAvisos.Add(emisiones.Count);
                return ActivatorUtilities.CreateInstance<EjecutorAvisosInternosInbound>(sp);
            });
        });
        using var servicio = ServicioDeAvisos(proveedor, reloj);

        var resultados = await servicio.ProcesarAsync(CancellationToken.None);

        resultados.Keys.Should().Contain([_tceX.Id, _tceY.Id]);
        alIniciarAvisos.Should().BeEmpty();
        var nuevoDia = await servicio.ProcesarAsync(CancellationToken.None);
        nuevoDia[_tceY.Id].Should().Be(ResultadoEmisionCaducidades.Apagada);
        nuevoDia[_tceX.Id].CadenaApagada.Should().BeFalse();
        alIniciarAvisos.Should().NotBeEmpty().And.OnlyContain(n => n == emisiones.Count);
        await using var datos = Contexto(_tceX.Id);
        (await datos.GruposDestinoAvisoInbound.SingleAsync()).UltimaPasadaCompletada.Should().Be(hoy.AddDays(1));
    }

    [Fact]
    public async Task La_espera_tras_fallar_caducidades_no_impide_la_pasada_de_medianoche_de_Madrid()
    {
        var reloj = await PrepararCorreoAsync([await CrearGestorCaeAsync(_tceX.Id)]);
        var correo = new CorreoDePrueba();
        var intentos = 0;
        await using var proveedor = ServiciosDeCorreo(reloj, correo, s =>
            s.AddScoped<EmisorCaducidadesInbound>(_ =>
            {
                intentos++;
                throw new InvalidOperationException("Fallo simulado de caducidades.");
            }));
        using var servicio = ServicioDeAvisos(proveedor, reloj);
        var hoy = DiaDeNegocio.Hoy(reloj);
        await servicio.ProcesarAsync(CancellationToken.None);
        var antes = intentos;
        antes.Should().BePositive();
        correo.Envios.Should().ContainSingle();

        reloj.Ahora = reloj.Ahora.AddMinutes(2);
        await servicio.ProcesarAsync(CancellationToken.None);
        intentos.Should().Be(antes);
        await using var datos = Contexto(_tceX.Id);
        (await datos.GruposDestinoAvisoInbound.SingleAsync()).UltimaPasadaCompletada.Should().Be(hoy.AddDays(1));
    }

    [Theory]
    [InlineData(60, 10)]
    [InlineData(1, 1)]
    public async Task El_plazo_global_cancela_el_correo_como_muy_tarde_a_medianoche_de_Madrid(
        int minutosHastaMedianoche, int minutosDePlazo)
    {
        var inicio = await PrepararCorreoAsync([await CrearGestorCaeAsync(_tceX.Id)]);
        var reloj = new RelojAvisos { Ahora = inicio.Ahora.AddMinutes(1 - minutosHastaMedianoche) };
        var correo = new CorreoBloqueado(reloj);
        await using var proveedor = ServiciosDeCorreo(reloj, correo);
        using var servicio = ServicioDeAvisos(proveedor, reloj);
        await servicio.ProcesarAsync(CancellationToken.None);

        reloj.Plazos.First().Plazo.Should().Be(TimeSpan.FromMinutes(minutosDePlazo));
        correo.Cancelado.Should().BeTrue();
        await using var datos = Contexto(_tceX.Id);
        (await datos.EntregasAvisoInbound.SingleAsync()).Estado.Should().Be(EstadoEntregaAvisoInbound.Pendiente);
    }

    private sealed class CorreoBloqueado(RelojAvisos reloj) : IEmailService
    {
        public bool Cancelado { get; private set; }

        public Task<Result> EnviarAsync(string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo,
            string? responderA = null, CancellationToken cancellationToken = default)
        {
            reloj.Plazos.First().Vencer();
            Cancelado = cancellationToken.IsCancellationRequested;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Result.Exito());
        }
    }

    private async Task<RelojDeCorreo> PrepararCorreoAsync(Guid[] cuentas, bool inicioSesion = false)
    {
        // El cruce de medianoche pasa de ayer a hoy dentro de la ventana de PostgreSQL.
        _relojAvisos.Ahora = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(DiaDeNegocio.De(DateTime.UtcNow))).AddHours(-12);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, cuentas);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        var regla = await datos.ReglasAvisoInbound.SingleAsync(r => !r.DeSerie);
        regla.EditarMensaje(true, inicioSesion, "Asunto con texto libre", "Cuerpo con texto libre");
        await datos.SaveChangesAsync();
        var medianoche = DiaDeNegocio.InicioEnUtc(regla.ActivaDesde.AddDays(1));
        return new RelojDeCorreo(new DateTimeOffset(medianoche).AddMinutes(-1));
    }

    private ServiceProvider ServiciosDeCorreo(TimeProvider reloj, IEmailService correo, Action<IServiceCollection>? configurar = null)
    {
        var servicios = new ServiceCollection();
        servicios.AddSingleton(reloj);
        servicios.AddSingleton(correo);
        servicios.AddScoped<ITenantsQueryContext>(_ => Contexto(_tceX.Id, sistema: true));
        servicios.AddScoped(_ => Contexto(AmbitoTenantExplicito.TenantIdActual!.Value, sistema: true));
        servicios.AddScoped<ILineaInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddScoped(sp => CrearEmisor(sp, reloj));
        servicios.AddSingleton<IHostEnvironment>(EntornoDePrueba.Desarrollo);
        servicios.AddSingleton(Options.Create(new SmtpEmailOptions { UrlBasePublica = "https://ejemplo.test/aplicacion" }));
        servicios.AddSingleton<ILogger<CorreoAvisosInternosInbound>>(NullLogger<CorreoAvisosInternosInbound>.Instance);
        servicios.AddScoped<ICanalAvisosInternosInbound, CorreoAvisosInternosInbound>();
        servicios.AddScoped<EjecutorAvisosInternosInbound>();
        configurar?.Invoke(servicios);
        return servicios.BuildServiceProvider();
    }

    private static EmisorCaducidadesInbound CrearEmisor(IServiceProvider sp, TimeProvider reloj)
    {
        var db = sp.GetRequiredService<CaeManagerDbContext>();
        return new(db, db, db, db, db, new ClavesDeBandejaSalida(db), new BandejaSalidaEventos(db, reloj), db);
    }

    private static CaducidadesInboundHostedService ServicioDeAvisos(IServiceProvider servicios, TimeProvider reloj,
        IConfiguration? configuracion = null) =>
        new(servicios.GetRequiredService<IServiceScopeFactory>(), eleccionLider: null!, reloj,
            NullLogger<CaducidadesInboundHostedService>.Instance,
            configuracion ?? new ConfigurationManager { ["Inbound:AvisosInternos:Habilitados"] = "true" });

    private sealed class RelojDeCorreo(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private sealed record Envio(string Destino, string Asunto, string Cuerpo, TipoAvisoCorreo Tipo, string? ResponderA);

    private sealed class CorreoDePrueba(Result? resultado = null, Action? trasEnviar = null) : IEmailService
    {
        public List<Envio> Envios { get; } = [];

        public Task<Result> EnviarAsync(string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo,
            string? responderA = null, CancellationToken cancellationToken = default)
        {
            Envios.Add(new(destinatarioEmail, asunto, WebUtility.HtmlDecode(cuerpoHtml), tipo, responderA));
            trasEnviar?.Invoke();
            return Task.FromResult(resultado ?? Result.Exito());
        }
    }
}
