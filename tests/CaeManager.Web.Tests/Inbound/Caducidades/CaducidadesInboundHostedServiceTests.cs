using System.Linq.Expressions;
using System.Reflection;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Inbound.Caducidades;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Web.Tests.Inbound.Caducidades;

/// <summary>
/// Servicio de fondo diario de caducidades de Inbound (IN-42): la espera hasta el ciclo siguiente cae en el primer segundo del
/// día de Madrid (también los días del cambio de hora) y un Tenant que falla espera 5, 10, 20… minutos antes del reintento. El
/// día de negocio que usa para emitir, y que no es el de UTC, se prueba de punta a punta en la suite de integración
/// (<c>CaducidadesInboundBajoRuntimeTests</c>), porque necesita el emisor real.
/// </summary>
public class CaducidadesInboundHostedServiceTests
{
    private static DateTimeOffset Utc(int anio, int mes, int dia, int hora, int minuto, int segundo = 0) =>
        new(anio, mes, dia, hora, minuto, segundo, TimeSpan.Zero);

    public static TheoryData<DateTimeOffset, DateTimeOffset> AntesDeMedianoche => new()
    {
        // Ahora (23:58 en Madrid) y la medianoche de Madrid siguiente, en UTC.
        { Utc(2026, 7, 14, 21, 58), Utc(2026, 7, 14, 22, 0) },
        { Utc(2026, 12, 14, 22, 58), Utc(2026, 12, 14, 23, 0) },
        // Octubre: el 25 empieza en verano (22:00 UTC del 24) y acaba en invierno (23:00 UTC del 25): dura 25 horas.
        { Utc(2026, 10, 24, 21, 58), Utc(2026, 10, 24, 22, 0) },
        { Utc(2026, 10, 25, 22, 58), Utc(2026, 10, 25, 23, 0) },
        // Marzo: el 29 empieza en invierno (23:00 UTC del 28) y acaba en verano (22:00 UTC del 29): dura 23 horas.
        { Utc(2026, 3, 28, 22, 58), Utc(2026, 3, 28, 23, 0) },
        { Utc(2026, 3, 29, 21, 58), Utc(2026, 3, 29, 22, 0) },
    };

    [Theory]
    [MemberData(nameof(AntesDeMedianoche))]
    public void La_espera_acaba_en_el_primer_segundo_del_dia_nuevo_de_Madrid_tambien_con_cambio_de_hora(
        DateTimeOffset ahora, DateTimeOffset medianoche)
    {
        var espera = CaducidadesInboundHostedService.EsperaHastaLaSiguienteComprobacion(ahora);

        espera.Should().Be(medianoche - ahora + CaducidadesInboundHostedService.MargenTrasMedianoche);
        DiaDeNegocio.De(ahora + espera).Should().Be(DiaDeNegocio.De(ahora).AddDays(1));
    }

    [Theory]
    [InlineData(2026, 7, 14, 10, 0)]
    [InlineData(2026, 10, 25, 1, 30)]   // en plena hora repetida del cambio de octubre
    [InlineData(2026, 3, 29, 1, 30)]    // justo después del salto de marzo
    [InlineData(2026, 10, 24, 22, 0)]   // la propia medianoche: el día siguiente queda a 25 horas
    public void Lejos_de_medianoche_se_comprueba_cada_quince_minutos(int anio, int mes, int dia, int hora, int minuto) =>
        CaducidadesInboundHostedService.EsperaHastaLaSiguienteComprobacion(Utc(anio, mes, dia, hora, minuto))
            .Should().Be(CaducidadesInboundHostedService.IntervaloMaximo);

    [Fact]
    public void A_medio_segundo_de_medianoche_la_espera_no_baja_del_margen_y_cae_en_el_dia_nuevo()
    {
        var ahora = Utc(2026, 10, 25, 23, 0) - TimeSpan.FromMilliseconds(500);

        var espera = CaducidadesInboundHostedService.EsperaHastaLaSiguienteComprobacion(ahora);

        espera.Should().BeGreaterThanOrEqualTo(CaducidadesInboundHostedService.MargenTrasMedianoche);
        DiaDeNegocio.De(ahora + espera).Should().Be(new DateOnly(2026, 10, 26));
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 40)]
    [InlineData(5, 60)]
    [InlineData(50, 60)]
    public void Tras_fallos_seguidos_la_espera_se_dobla_hasta_una_hora(int fallos, int minutos) =>
        CaducidadesInboundHostedService.EsperaTrasFallos(fallos).Should().Be(TimeSpan.FromMinutes(minutos));

    [Fact]
    public async Task Con_linea_vigente_solo_la_pasada_encendida_cierra_el_dia_hasta_la_medianoche_de_Madrid()
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 22, 58));
        var tenant = new Tenant("Tenant TCE de prueba");
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        using var servicios = ServiciosConConfiguracion(tenant, configuracion, () => LineaVigente(tenant.Id, reloj));
        using var servicio = new CaducidadesInboundHostedService(servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, reloj, new RegistroDeErrores());

        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeTrue();
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encender_C1_el_mismo_dia_recupera_la_pasada_de_Empresa_sin_linea_o_si_falla_su_consulta(bool fallaConsulta)
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 10, 0));
        var tenant = new Tenant("Tenant TCE de prueba");
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var consultas = 0;
        var emisiones = new List<DateOnly>();
        using var servicios = ServiciosConConfiguracion(tenant, configuracion, () =>
        {
            consultas++;
            return fallaConsulta ? throw new TimeoutException() : new LineasInbound();
        }, emisiones.Add);
        using var servicio = new CaducidadesInboundHostedService(servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, reloj, new RegistroDeErrores());

        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeTrue();
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        if (fallaConsulta)
        {
            reloj.Avanzar(TimeSpan.FromMinutes(4));
            (await servicio.ProcesarAsync(default)).Should().BeEmpty();
            consultas.Should().Be(1);
            reloj.Avanzar(TimeSpan.FromMinutes(1));
        }
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        consultas.Should().Be(2);
        reloj.Avanzar(TimeSpan.FromMinutes(fallaConsulta ? 9 : 59));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(2);
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(3);
        emisiones.Should().Equal(new DateOnly(2026, 12, 5));
    }

    [Fact]
    public Task Con_C1_activa_y_sin_avisos_internos_la_linea_vencida_se_reconsulta_a_la_hora_y_solo_la_vigente_cierra_el_dia() =>
        ComprobarRecontratacionAsync(recontratarDuranteEmision: false);

    [Fact]
    public Task Recontratar_la_linea_durante_la_emision_no_cierra_el_dia_y_se_reintenta_a_la_hora() =>
        ComprobarRecontratacionAsync(recontratarDuranteEmision: true);

    [Fact]
    public async Task Sin_linea_y_con_C1_activa_se_emite_una_vez_por_dia_de_Madrid_aunque_la_espera_cruce_medianoche()
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 22, 58));
        var tenant = new Tenant("Tenant TCE de prueba");
        var consultas = 0;
        var emisiones = new List<DateOnly>();
        using var servicios = ServiciosConC1Activa(tenant, reloj, () =>
        {
            consultas++;
            return new LineasInbound();
        }, emisiones.Add);
        using var servicio = new CaducidadesInboundHostedService(servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, reloj, new RegistroDeErrores());

        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        reloj.Avanzar(TimeSpan.FromMinutes(2)); // Medianoche de Madrid, todavía el mismo día UTC.
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        reloj.Avanzar(TimeSpan.FromMinutes(59));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(2);
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(3);
        reloj.Avanzar(TimeSpan.FromDays(2));
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        reloj.Avanzar(TimeSpan.FromHours(1));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(5);
        emisiones.Should().Equal(new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 6), new DateOnly(2026, 12, 8));
    }

    [Fact]
    public Task Recontratar_en_el_dia_siguiente_recupera_la_emision_y_cierra_ese_dia() =>
        ComprobarRecontratacionAsync(recontratarDuranteEmision: false, alDiaSiguiente: true);

    private static async Task ComprobarRecontratacionAsync(bool recontratarDuranteEmision, bool alDiaSiguiente = false)
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 10, 0));
        var tenant = new Tenant("Tenant TCE de prueba");
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var lineas = LineaVigente(tenant.Id, reloj);
        lineas.ProductosContratados.Single().Finalizar(ahora, ahora);
        var consultas = 0;
        using var servicios = ServiciosConC1Activa(tenant, reloj, () =>
        {
            consultas++;
            return lineas;
        }, _ =>
        {
            if (recontratarDuranteEmision && consultas == 1)
                lineas = LineaVigente(tenant.Id, reloj);
        });
        using var servicio = new CaducidadesInboundHostedService(servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, reloj, new RegistroDeErrores());

        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        if (alDiaSiguiente)
        {
            reloj.Avanzar(TimeSpan.FromDays(1));
            (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        }
        reloj.Avanzar(TimeSpan.FromMinutes(59));
        if (!recontratarDuranteEmision)
            lineas = LineaVigente(tenant.Id, reloj);
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(alDiaSiguiente ? 2 : 1);
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(alDiaSiguiente ? 4 : 3);
    }

    [Fact]
    public async Task La_baja_durante_la_emision_deja_el_dia_abierto_y_recontratar_por_la_tarde_recupera_la_pasada_de_Trabajadores()
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 10, 0));
        var tenant = new Tenant("Tenant TCE de prueba");
        var lineas = LineaVigente(tenant.Id, reloj);
        var consultas = 0;
        var emisiones = 0;
        using var servicios = ServiciosConC1Activa(tenant, reloj, () =>
        {
            consultas++;
            return lineas;
        }, _ =>
        {
            if (++emisiones == 1)
            {
                var ahora = reloj.GetUtcNow().UtcDateTime;
                lineas.ProductosContratados.Single().Finalizar(ahora, ahora);
            }
        });
        using var servicio = new CaducidadesInboundHostedService(servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, reloj, new RegistroDeErrores());

        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        reloj.Avanzar(TimeSpan.FromMinutes(59));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(2);
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(3);
        reloj.Avanzar(TimeSpan.FromHours(3));
        lineas = LineaVigente(tenant.Id, reloj);
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(5);
        emisiones.Should().Be(2);
    }

    [Fact]
    public async Task Si_falla_la_segunda_consulta_se_conserva_la_emision_y_se_reintenta_tras_un_solo_fallo()
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 10, 0));
        var tenant = new Tenant("Tenant TCE de prueba");
        var registro = new RegistroDeErrores();
        var consultas = 0;
        using var servicios = ServiciosConC1Activa(tenant, reloj, () => (++consultas) switch
        {
            2 => throw new TimeoutException(),
            3 => new LineasInbound(),
            _ => LineaVigente(tenant.Id, reloj)
        });
        using var servicio = new CaducidadesInboundHostedService(servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, reloj, registro);

        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        consultas.Should().Be(2);
        registro.Errores.Should().Be(1);
        reloj.Avanzar(TimeSpan.FromMinutes(4));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(2);
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty("la pasada de Empresa ya se hizo y ahora falta la línea");
        consultas.Should().Be(3);
        reloj.Avanzar(TimeSpan.FromHours(1));
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(5);
        registro.Errores.Should().Be(1);
    }

    [Fact]
    public async Task Si_falla_la_consulta_de_linea_se_emite_sin_cerrar_y_se_reintenta_a_los_5_y_10_minutos()
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 10, 0));
        var tenant = new Tenant("Tenant TCE de prueba");
        var registro = new RegistroDeErrores();
        var consultas = 0;
        using var servicios = ServiciosConC1Activa(tenant, reloj, () =>
            ++consultas <= 2 ? throw new TimeoutException() : LineaVigente(tenant.Id, reloj));
        using var servicio = new CaducidadesInboundHostedService(servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, reloj, registro);

        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        registro.Errores.Should().Be(1);
        reloj.Avanzar(TimeSpan.FromMinutes(4));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(1);
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        registro.Errores.Should().Be(2);
        reloj.Avanzar(TimeSpan.FromMinutes(9));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(2);
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        consultas.Should().Be(4);
    }

    [Fact]
    public async Task Si_fallan_la_consulta_y_el_emisor_se_registran_ambos_fallos_y_se_espera_una_sola_vez()
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 10, 0));
        var tenant = new Tenant("Tenant TCE de prueba");
        var registro = new RegistroQueCapturaTodo<CaducidadesInboundHostedService>();
        var consultas = 0;
        using var servicios = ServiciosConC1Activa(tenant, reloj, () =>
            ++consultas == 1 ? throw new TimeoutException() : new LineasInbound(), _ =>
        {
            if (consultas == 1)
                throw new IOException();
        });
        using var servicio = new CaducidadesInboundHostedService(servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, reloj, registro);

        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        registro.Entradas.Should().ContainSingle(e => e.Contenido.Contains("Diagnostico=TimeoutException"));
        registro.Entradas.Should().ContainSingle(e => e.Contenido.Contains("Diagnostico=IOException"));
        reloj.Avanzar(TimeSpan.FromMinutes(4));
        (await servicio.ProcesarAsync(default)).Should().BeEmpty();
        reloj.Avanzar(TimeSpan.FromMinutes(1));
        (await servicio.ProcesarAsync(default))[tenant.Id].CadenaApagada.Should().BeFalse();
    }

    [Fact]
    public async Task Un_Tenant_que_falla_espera_5_10_y_20_minutos_antes_de_reintentarse()
    {
        // El emisor no está registrado en este proveedor: resolverlo falla, que es el fallo del Tenant que se quiere observar.
        var reloj = new RelojManual(Utc(2026, 12, 5, 10, 0));
        var registro = new RegistroDeErrores();
        var servicio = Servicio(reloj, registro, [new Tenant("Tenant TCE de prueba")]);

        async Task<int> PasadaAsync(TimeSpan despues)
        {
            reloj.Avanzar(despues);
            await servicio.ProcesarAsync(CancellationToken.None);
            return registro.Errores;
        }

        (await PasadaAsync(TimeSpan.Zero)).Should().Be(1, "primer fallo");
        (await PasadaAsync(TimeSpan.FromMinutes(4))).Should().Be(1, "a los 4 minutos aún espera");
        (await PasadaAsync(TimeSpan.FromMinutes(1))).Should().Be(2, "a los 5 se reintenta y vuelve a fallar");
        (await PasadaAsync(TimeSpan.FromMinutes(9))).Should().Be(2, "ahora espera 10");
        (await PasadaAsync(TimeSpan.FromMinutes(1))).Should().Be(3);
        (await PasadaAsync(TimeSpan.FromMinutes(19))).Should().Be(3, "ahora espera 20");
        (await PasadaAsync(TimeSpan.FromMinutes(1))).Should().Be(4);
    }

    [Fact]
    public async Task La_espera_de_un_Tenant_que_falla_no_frena_a_los_demas()
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 10, 0));
        var registro = new RegistroDeErrores();
        var servicio = Servicio(reloj, registro, [new Tenant("Tenant TCE A"), new Tenant("Tenant TCE B")]);

        await servicio.ProcesarAsync(CancellationToken.None);
        registro.Errores.Should().Be(2, "cada Tenant falla por su cuenta y el segundo se intenta aunque el primero fallara");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("invalido")]
    [InlineData("")]
    public async Task Apagado_no_resuelve_el_contexto_de_linea_ni_el_ejecutor(string? valor)
    {
        var configuracion = new ConfigurationManager { ["Inbound:AvisosInternos:Habilitados"] = valor };
        var contexto = DispatchProxy.Create<ITenantsQueryContext, ContextoDeTenantsFalso>();
        ((ContextoDeTenantsFalso)(object)contexto).Lista = [new Tenant("Tenant TCE de prueba")];
        var llamadas = 0;
        using var proveedor = new ServiceCollection().AddSingleton(contexto)
            .AddScoped<ILineaInboundQueryContext>(_ =>
            {
                llamadas++;
                throw new InvalidOperationException();
            })
            .AddScoped<EjecutorAvisosInternosInbound>(_ =>
            {
                llamadas++;
                throw new InvalidOperationException();
            }).BuildServiceProvider();
        var registro = new RegistroDeErrores();
        using var servicio = new CaducidadesInboundHostedService(proveedor.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, new RelojManual(Utc(2026, 12, 5, 10, 0)), registro, configuracion);

        await servicio.ProcesarAsync(CancellationToken.None);

        llamadas.Should().Be(0);
        registro.Errores.Should().Be(1, "solo falla la resolución del emisor de caducidades, que sigue activo");
    }

    [Fact]
    public Task Si_un_Tenant_propietario_agota_el_plazo_el_siguiente_abre_el_proximo_ciclo() =>
        ComprobarRotacionAsync(interrumpido: 0);

    [Fact]
    public Task Si_el_primero_termina_y_el_plazo_corta_al_segundo_el_segundo_abre_el_proximo_ciclo() =>
        ComprobarRotacionAsync(interrumpido: 1);

    private static async Task ComprobarRotacionAsync(int interrumpido)
    {
        var reloj = new RelojManual(Utc(2026, 12, 5, 10, 0));
        var contexto = DispatchProxy.Create<ITenantsQueryContext, ContextoDeTenantsFalso>();
        var tenants = new[] { new Tenant("Primero"), new Tenant("Segundo") }.OrderBy(t => t.Id).ToArray();
        ((ContextoDeTenantsFalso)(object)contexto).Lista = [tenants[1], tenants[0]];
        var turnos = new List<Guid>();
        using var proveedor = new ServiceCollection().AddSingleton(contexto)
            .AddScoped<ILineaInboundQueryContext>(_ =>
            {
                var id = AmbitoTenantExplicito.TenantIdActual!.Value;
                turnos.Add(id);
                if (turnos.Count == interrumpido + 1)
                {
                    reloj.VencerPlazo();
                    throw new OperationCanceledException();
                }
                return LineaVigente(id, reloj);
            }).BuildServiceProvider();
        using var servicio = new CaducidadesInboundHostedService(proveedor.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, reloj, new RegistroDeErrores(),
            new ConfigurationManager { ["Inbound:AvisosInternos:Habilitados"] = "true" });

        await servicio.ProcesarAsync(CancellationToken.None);
        turnos.Should().Equal(tenants.Take(interrumpido + 1).Select(t => t.Id));
        await servicio.ProcesarAsync(CancellationToken.None);
        turnos.Skip(interrumpido + 1).Should().Equal(tenants[1].Id, tenants[0].Id);
    }

    [Fact]
    public async Task El_registro_del_fallo_de_avisos_conserva_el_tipo_sin_la_direccion()
    {
        const string correo = "persona@ejemplo.test";
        var registro = new RegistroQueCapturaTodo<CaducidadesInboundHostedService>();
        var contexto = DispatchProxy.Create<ITenantsQueryContext, ContextoDeTenantsFalso>();
        var tenant = new Tenant("Tenant TCE de prueba");
        ((ContextoDeTenantsFalso)(object)contexto).Lista = [tenant];
        using var proveedor = new ServiceCollection().AddSingleton(contexto)
            .AddScoped<ILineaInboundQueryContext>(_ => throw new IOException(correo))
            .BuildServiceProvider();
        using var servicio = new CaducidadesInboundHostedService(proveedor.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, TimeProvider.System, registro,
            new ConfigurationManager { ["Inbound:AvisosInternos:Habilitados"] = "true" });

        await servicio.ProcesarAsync(CancellationToken.None);

        registro.DebeEstarLimpioDeDatosPersonales(correo);
        registro.Entradas.Should().ContainSingle(e => e.Contenido.Contains("Tipo=IOException"))
            .Which.Contenido.Should().Contain($"TenantId={tenant.Id}");
    }

    [Fact]
    public void Registra_por_Tenant_los_recuentos_incluso_si_solo_hay_exclusiones()
    {
        var registro = new RegistroQueCapturaTodo<CaducidadesInboundHostedService>();
        using var servicio = new CaducidadesInboundHostedService(null!, null!, TimeProvider.System, registro);
        var tenantId = Guid.NewGuid();
        servicio.RegistrarResultado(tenantId, new(0, 0, 0, 0)
        {
            Exclusiones = new Dictionary<string, int> { ["ParticipacionAmbigua"] = 3 },
        });
        servicio.RegistrarResultado(tenantId, new(0, 0, 0, 2)
        {
            FallosPorTipo = new Dictionary<string, int> { ["CanalCerrado"] = 2 },
        });

        registro.Entradas.Should().OnlyContain(e => e.Contenido.Contains($"TenantId={tenantId}"));
        registro.Entradas.Should().ContainSingle(e => e.Contenido.Contains("Motivo=ParticipacionAmbigua Cantidad=3"));
        registro.Entradas.Should().ContainSingle(e => e.Contenido.Contains("Tipo=CanalCerrado Cantidad=2"));
    }

    private static ServiceProvider ServiciosConC1Activa(Tenant tenant, RelojManual reloj,
        Func<ILineaInboundQueryContext> consultarLinea, Action<DateOnly>? alEmitir = null)
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        return ServiciosConConfiguracion(tenant, configuracion, consultarLinea, alEmitir);
    }

    private static ServiceProvider ServiciosConConfiguracion(Tenant tenant, ConfiguracionInboundTenant configuracion,
        Func<ILineaInboundQueryContext> consultarLinea, Action<DateOnly>? alEmitir = null)
    {
        var contexto = DispatchProxy.Create<ITenantsQueryContext, ContextoDeTenantsFalso>();
        ((ContextoDeTenantsFalso)(object)contexto).Lista = [tenant];
        var datos = new DatosDeCaducidades(configuracion) { AlEmitir = alEmitir };
        var contratos = DispatchProxy.Create<IContratosAccesoQueryContext, ContratosVacios>();
        return new ServiceCollection().AddSingleton(contexto)
            .AddScoped<ILineaInboundQueryContext>(_ => new ConsultaDeLinea(consultarLinea))
            .AddSingleton(new EmisorCaducidadesInbound(datos, contratos, datos, null!, null!, null!, null!, null!))
            .BuildServiceProvider();
    }

    private static CaducidadesInboundHostedService Servicio(RelojManual reloj, RegistroDeErrores registro, List<Tenant> tenants)
    {
        var contexto = DispatchProxy.Create<ITenantsQueryContext, ContextoDeTenantsFalso>();
        ((ContextoDeTenantsFalso)(object)contexto).Lista = tenants;
        var proveedor = new ServiceCollection().AddSingleton(contexto).BuildServiceProvider();
        return new CaducidadesInboundHostedService(
            proveedor.GetRequiredService<IServiceScopeFactory>(), eleccionLider: null!, reloj, registro);
    }

    // ── Dobles ──────────────────────────────────────────────────────────────────

    private sealed class RelojManual(DateTimeOffset inicio) : TimeProvider
    {
        private DateTimeOffset _ahora = inicio;
        public Action VencerPlazo { get; private set; } = null!;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            VencerPlazo = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Avanzar(TimeSpan intervalo) => _ahora += intervalo;

        public override DateTimeOffset GetUtcNow() => _ahora;
    }

    private sealed class RegistroDeErrores : ILogger<CaducidadesInboundHostedService>
    {
        public int Errores { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                Errores++;
        }
    }

    /// <summary>Un <see cref="ITenantsQueryContext"/> que solo contesta a <c>Tenants</c>; lo demás no se debe pedir.</summary>
    public class ContextoDeTenantsFalso : DispatchProxy
    {
        public List<Tenant> Lista { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_Tenants"
                ? new ConsultaAsincrona<Tenant>(Lista.AsQueryable())
                : throw new NotSupportedException($"El servicio de caducidades no debería pedir {targetMethod?.Name}.");
    }

    public class ContratosVacios : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_ContratosAcceso"
                ? new ConsultaAsincrona<ContratoAcceso>(Array.Empty<ContratoAcceso>().AsQueryable())
                : throw new NotSupportedException();
    }

    private sealed class DatosDeCaducidades(ConfiguracionInboundTenant configuracion)
        : IConfiguracionInboundQueryContext, IEvidenciasInboundQueryContext
    {
        public IQueryable<ConfiguracionInboundTenant> ConfiguracionesInboundTenant =>
            new ConsultaAsincrona<ConfiguracionInboundTenant>(new[] { configuracion }.AsQueryable());
        public IQueryable<CambioConfiguracionInbound> CambiosConfiguracionInbound => throw new NotSupportedException();
        public IQueryable<CaeManager.Domain.Inbound.EvidenciasInbound.EvidenciaInbound> EvidenciasInbound =>
            throw new NotSupportedException();
        public Action<DateOnly>? AlEmitir { get; init; }
        public ConfirmarLoteCaducidades EvidenciasDeTrabajadoresParaCaducidades(DateOnly dia)
        {
            AlEmitir?.Invoke(dia);
            return (_, _) => Task.FromResult(Array.Empty<Guid>());
        }
    }

    private static LineasInbound LineaVigente(Guid tenantId, TimeProvider reloj)
    {
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var linea = ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorPrueba",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, ahora.AddDays(-1), ahora);
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(linea, tenantId);
        return new(linea);
    }

    // Las dos comprobaciones de vigencia comparten ámbito, pero cada una lee la línea de nuevo.
    private sealed class ConsultaDeLinea(Func<ILineaInboundQueryContext> consultar) : ILineaInboundQueryContext
    {
        public IQueryable<ProductoContratado> ProductosContratados => consultar().ProductosContratados;
    }

    private sealed class LineasInbound(params ProductoContratado[] lineas) : ILineaInboundQueryContext
    {
        public IQueryable<ProductoContratado> ProductosContratados { get; } =
            new ConsultaAsincrona<ProductoContratado>(lineas.AsQueryable());
    }

    private sealed class ConsultaAsincrona<T>(IQueryable<T> interna) : IOrderedQueryable<T>, IAsyncEnumerable<T>
    {
        public Type ElementType => interna.ElementType;
        public Expression Expression => interna.Expression;
        public IQueryProvider Provider { get; } = new ProveedorAsincrono(interna.Provider);

        public IEnumerator<T> GetEnumerator() => interna.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => interna.GetEnumerator();

        public async IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            foreach (var elemento in interna)
                yield return elemento;
            await Task.CompletedTask;
        }

        private sealed class ProveedorAsincrono(IQueryProvider interno) : IAsyncQueryProvider
        {
            public IQueryable CreateQuery(Expression expression) => interno.CreateQuery(expression);

            public IQueryable<TElement> CreateQuery<TElement>(Expression expression) =>
                new ConsultaAsincrona<TElement>(interno.CreateQuery<TElement>(expression));

            public object? Execute(Expression expression) => interno.Execute(expression);

            public TResult Execute<TResult>(Expression expression) => interno.Execute<TResult>(expression);

            public TResult ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken = default) =>
                typeof(TResult) == typeof(Task<bool>)
                    ? (TResult)(object)Task.FromResult(interno.Execute<bool>(expression))
                    : typeof(TResult) == typeof(Task<ConfiguracionInboundTenant>)
                        ? (TResult)(object)Task.FromResult(interno.Execute<ConfiguracionInboundTenant>(expression))
                        : throw new NotSupportedException();
        }
    }
}
