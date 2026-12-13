using System.Threading.Channels;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Soporte;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Inbound.Caducidades;
using CaeManager.Infrastructure.Inbound.Cumplimiento;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Caducidades;

/// <summary>
/// Servicio diario de caducidades de Inbound (IN-42) sobre <see cref="ArnesDeArranqueRuntime"/>: conecta como
/// <c>cae_app_runtime</c> con la RLS forzada y los interceptores reales. Los servicios se componen a mano en
/// <see cref="CrearArnesAsync"/>. Dos Tenants TCE con la cadena C-1 encendida (X e Y), cada uno con sus datos, y un tercero (Z)
/// con documentos vencidos pero la cadena apagada. Lo que se comprueba se lee como propietario, sin la RLS.
/// <b>Solo corre en CI</b> (suite de integración).
/// </summary>
public class CaducidadesInboundBajoRuntimeTests
{
    private static readonly DateTimeOffset Ahora = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Hoy = new(2026, 12, 5);

    private readonly Tenant _tenantX = new("Tenant TCE X");
    private readonly Tenant _tenantY = new("Tenant TCE Y");
    private readonly Tenant _tenantZ = new("Tenant TCE Z con la cadena apagada");
    private readonly Tenant _tec = new("Tenant TEC de prueba");
    private readonly Guid _usuario = Guid.NewGuid();
    private readonly RelojFijo _reloj = new(Ahora);

    private readonly Dictionary<Guid, Guid> _contratoPorTenant = [];

    [Fact]
    public async Task Cada_Tenant_emite_solo_los_hechos_de_sus_propios_contratos_y_el_apagado_no_emite_nada()
    {
        await using var arnes = await CrearArnesAsync();

        var resultados = await Servicio(arnes).ProcesarAsync(CancellationToken.None);

        // Lo que dice el emisor antes de leer la bandeja: si falla aquí, no calculó (o falló el Tenant); si falla abajo, no se guardó.
        resultados.Should().ContainKey(_tenantZ.Id).WhoseValue.CadenaApagada.Should().BeTrue();
        foreach (var tenant in new[] { _tenantX, _tenantY })
        {
            resultados.Should().ContainKey(tenant.Id, "la pasada del Tenant no falló")
                .WhoseValue.Should().Be(new ResultadoEmisionCaducidades(false, 1, 1, 0));
        }

        foreach (var tenant in new[] { _tenantX, _tenantY })
        {
            (await ContarAsync(arnes, tenant.Id, DocumentoCaducado.TipoEstable)).Should().Be(1, "un seguro caducado");
            (await ContarAsync(arnes, tenant.Id, DocumentoPorVencer.TipoEstable)).Should().Be(1, "una formación que vence dentro de 30 días");
            (await AgregadosAsync(arnes, tenant.Id)).Should().OnlyContain(a => a == _contratoPorTenant[tenant.Id],
                "ningún hecho refiere al contrato de otro Tenant");
        }

        (await ContarAsync(arnes, _tenantZ.Id, null)).Should().Be(0, "la cadena C-1 de Z está apagada");
    }

    [Fact]
    public async Task Sin_usuario_se_emite_la_caducidad_del_Trabajador_aunque_no_haya_asignacion()
    {
        var trabajador = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(trabajadorDeX: trabajador);

        var resultados = await Servicio(arnes).ProcesarAsync(CancellationToken.None);

        resultados.Should().ContainKey(_tenantX.Id).WhoseValue.Should().Be(new ResultadoEmisionCaducidades(false, 2, 1, 0));
        var caducados = await EventosAsync(arnes, _tenantX.Id, DocumentoCaducado.TipoEstable);
        caducados.Should().ContainSingle(e => e.Payload.Contains(trabajador.ToString()));
    }

    [Fact]
    public async Task Con_la_cadena_apagada_se_publica_el_recalculo_una_vez_por_dia()
    {
        var publicaciones = 0;
        await using var arnes = await CrearArnesAsync(configurar: s =>
        {
            s.AddScoped<PublicadorCumplimientoInbound>();
            s.AddScoped<IClavesDeBandejaSalida>(sp => new ClavesConObservador(
                new ClavesDeBandejaSalida(sp.GetRequiredService<CaeManagerDbContext>()), tipo =>
                {
                    if (tipo == RecalcularCumplimientoInbound.TipoEstable && AmbitoTenantExplicito.TenantIdActual == _tenantZ.Id)
                        publicaciones++;
                }));
        });
        var servicio = Servicio(arnes);
        var contrato = _contratoPorTenant[_tenantZ.Id];

        await servicio.ProcesarAsync(CancellationToken.None);
        await servicio.ProcesarAsync(CancellationToken.None);

        publicaciones.Should().Be(1);
        var primerDia = await EventosAsync(arnes, _tenantZ.Id, RecalcularCumplimientoInbound.TipoEstable);
        primerDia.Should().ContainSingle().Which.ClaveIdempotencia.Should().Be($"dia:{Hoy.DayNumber}:{contrato:N}");

        var diaSiguiente = Hoy.AddDays(1);
        _reloj.Avanzar(TimeSpan.FromDays(1));
        await servicio.ProcesarAsync(CancellationToken.None);

        publicaciones.Should().Be(2);
        var eventos = await EventosAsync(arnes, _tenantZ.Id, RecalcularCumplimientoInbound.TipoEstable);
        eventos.Should().OnlyContain(e => e.AgregadoId == contrato);
        eventos.Select(e => e.ClaveIdempotencia).Should()
            .BeEquivalentTo([$"dia:{Hoy.DayNumber}:{contrato:N}", $"dia:{diaSiguiente.DayNumber}:{contrato:N}"]);
        (await ContarAsync(arnes, _tenantZ.Id, null)).Should().Be(0);
    }

    [Fact]
    public async Task Tras_el_fallo_del_segundo_lote_se_reintenta_solo_el_Tenant_propietario_afectado()
    {
        var lote = EmisorCaducidadesInbound.EventosPorGuardado;
        var guardadosDeX = 0;
        await using var arnes = await CrearArnesAsync(requisitosExtraDeX: lote - 1, configurar: s =>
        {
            s.AddScoped<ITenantsQueryContext>(sp => new CatalogoConPrimero(
                sp.GetRequiredService<CaeManagerDbContext>(), _tenantX.Id));
            s.AddScoped<IUnitOfWork>(sp => new UnidadConFallo(
                sp.GetRequiredService<CaeManagerDbContext>(),
                () => AmbitoTenantExplicito.TenantIdActual == _tenantX.Id && ++guardadosDeX == 2));
        });
        var servicio = Servicio(arnes);

        var primeraPasada = await servicio.ProcesarAsync(CancellationToken.None);

        guardadosDeX.Should().Be(2);
        primeraPasada.Should().NotContainKey(_tenantX.Id);
        primeraPasada.Should().ContainKey(_tenantY.Id).WhoseValue.Should().Be(new ResultadoEmisionCaducidades(false, 1, 1, 0));
        var primerLote = await EventosAsync(arnes, _tenantX.Id);
        primerLote.Should().HaveCount(lote);
        (await ContarAsync(arnes, _tenantY.Id, null)).Should().Be(2);

        _reloj.Avanzar(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        (await servicio.ProcesarAsync(CancellationToken.None)).Should().BeEmpty();
        guardadosDeX.Should().Be(2, "todavía no se cumplieron los cinco minutos");
        _reloj.Avanzar(TimeSpan.FromSeconds(1));

        var reintento = await servicio.ProcesarAsync(CancellationToken.None);

        reintento.Keys.Should().Equal(_tenantX.Id);
        var resultado = reintento[_tenantX.Id];
        (resultado.Caducados + resultado.PorVencer).Should().Be(1);
        resultado.YaEmitidos.Should().Be(lote);
        var eventos = await EventosAsync(arnes, _tenantX.Id);
        eventos.Select(e => e.Id).Should().Contain(primerLote.Select(e => e.Id));
        eventos.Select(e => (e.Tipo, e.ClaveIdempotencia)).Should().HaveCount(lote + 1).And.OnlyHaveUniqueItems();
        (await ContarAsync(arnes, _tenantY.Id, null)).Should().Be(2);
    }

    [Fact]
    public async Task Repetir_la_pasada_el_mismo_dia_y_los_dias_siguientes_no_duplica_ningun_hecho()
    {
        await using var arnes = await CrearArnesAsync();

        await Servicio(arnes).ProcesarAsync(CancellationToken.None);
        var tras1 = await ContarAsync(arnes, null, null);
        tras1.Should().Be(4);

        // Un servicio nuevo no recuerda su marca en memoria (otra ranura tras un relevo): la pasada se repite entera.
        await Servicio(arnes).ProcesarAsync(CancellationToken.None);
        (await ContarAsync(arnes, null, null)).Should().Be(tras1, "las claves ya registradas no se vuelven a registrar");

        // Al día siguiente el caducado no se repite, y el por vencer de 30 días tampoco (ahora vence dentro de 29: la misma ola).
        _reloj.Avanzar(TimeSpan.FromDays(1));
        await Servicio(arnes).ProcesarAsync(CancellationToken.None);
        (await ContarAsync(arnes, null, DocumentoCaducado.TipoEstable)).Should().Be(2);
        (await ContarAsync(arnes, null, DocumentoPorVencer.TipoEstable)).Should().Be(2);
    }

    [Fact]
    public async Task El_dia_de_negocio_es_el_de_Madrid_y_no_el_de_UTC()
    {
        // A las 23:30 UTC del 05/12 ya es 06/12 en Madrid (UTC+1). Un tercer documento vence el 05/12: con el día de negocio
        // ya caducó (hoy es 06/12); con el día de UTC todavía valdría (es el día del vencimiento) y no se emitiría.
        await using var arnes = await CrearArnesAsync(conDocumentoQueVenceHoy: true);
        _reloj.Avanzar(TimeSpan.FromHours(13.5));
        _reloj.GetUtcNow().Should().Be(new DateTimeOffset(2026, 12, 5, 23, 30, 0, TimeSpan.Zero));

        await Servicio(arnes).ProcesarAsync(CancellationToken.None);

        foreach (var tenant in new[] { _tenantX, _tenantY })
            (await ContarAsync(arnes, tenant.Id, DocumentoCaducado.TipoEstable)).Should().Be(2, "el seguro y el documento que vencía el 05/12");
    }

    [Fact]
    public async Task El_bucle_hospedado_espera_el_liderazgo_y_procesa_el_nuevo_dia_de_Madrid()
    {
        var consultasAlCatalogo = 0;
        await using var arnes = await CrearArnesAsync(conDocumentoQueVenceHoy: true, configurar: s =>
        {
            s.AddScoped<PublicadorCumplimientoInbound>();
            s.AddScoped<ITenantsQueryContext>(sp =>
            {
                consultasAlCatalogo++;
                return sp.GetRequiredService<CaeManagerDbContext>();
            });
        });
        var diaSiguiente = Hoy.AddDays(1);
        var antesDeMedianoche = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(diaSiguiente).AddSeconds(-2));
        _reloj.Avanzar(antesDeMedianoche - _reloj.GetUtcNow());
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(
            [new("ConnectionStrings:CaeManagerDbRuntime", BaseDatosPostgresDePruebas.CadenaComoRuntime(arnes.CadenaPropietario))]).Build();
        var eleccion = new EleccionLiderPostgresService(configuracion, new EntornoDePrueba("Production"));
        using var servicio = new CaducidadesInboundHostedService(arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccion, _reloj, NullLogger<CaducidadesInboundHostedService>.Instance);
        var bloqueoTomado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var otraReplica = eleccion.IntentarEjecutarComoLiderAsync(CaducidadesInboundHostedService.ClaveDeLider, async ct =>
        {
            bloqueoTomado.TrySetResult();
            await liberar.Task.WaitAsync(ct);
        }, plazo.Token);

        try
        {
            await bloqueoTomado.Task.WaitAsync(plazo.Token);
            await servicio.StartAsync(plazo.Token);
            var (espera, vencer) = await _reloj.Esperas.Reader.ReadAsync(plazo.Token);
            espera.Should().Be(TimeSpan.FromSeconds(3), "el siguiente ciclo cae un segundo después de medianoche en Madrid");
            consultasAlCatalogo.Should().Be(0);
            (await ContarAsync(arnes, null, null)).Should().Be(0);
            (await ContarAsync(arnes, null, RecalcularCumplimientoInbound.TipoEstable)).Should().Be(0);

            liberar.TrySetResult();
            (await otraReplica).Should().BeTrue();
            _reloj.Avanzar(espera);
            vencer();
            await _reloj.Esperas.Reader.ReadAsync(plazo.Token);

            consultasAlCatalogo.Should().Be(1);
            foreach (var tenant in new[] { _tenantX, _tenantY })
                (await ContarAsync(arnes, tenant.Id, DocumentoCaducado.TipoEstable)).Should().Be(2);
            var eventos = await EventosAsync(arnes, _tenantX.Id, RecalcularCumplimientoInbound.TipoEstable);
            eventos.Should().ContainSingle().Which.ClaveIdempotencia.Should()
                .Be($"dia:{diaSiguiente.DayNumber}:{_contratoPorTenant[_tenantX.Id]:N}");
            (await ContarAsync(arnes, _tenantZ.Id, null)).Should().Be(0);
        }
        finally
        {
            liberar.TrySetResult();
            await servicio.StopAsync(CancellationToken.None);
            await otraReplica;
        }
    }

    [Fact]
    public async Task Una_pasada_del_mismo_servicio_en_el_mismo_dia_no_vuelve_a_leer_el_Tenant()
    {
        await using var arnes = await CrearArnesAsync();
        var servicio = Servicio(arnes);

        (await servicio.ProcesarAsync(CancellationToken.None)).Should().NotBeEmpty();
        (await servicio.ProcesarAsync(CancellationToken.None)).Should().BeEmpty("la marca del día evita repetir la pasada");
    }

    [Fact]
    public async Task Un_fallo_del_recalculo_no_invalida_las_caducidades_y_solo_se_reintenta_el_recalculo()
    {
        var fallar = true;
        await using var arnes = await CrearArnesAsync(configurar: s => s.AddScoped<PublicadorCumplimientoInbound>(sp =>
            fallar ? throw new InvalidOperationException("Fallo de publicación simulado") :
                ActivatorUtilities.CreateInstance<PublicadorCumplimientoInbound>(sp)));
        var servicio = Servicio(arnes);

        var resultados = await servicio.ProcesarAsync(CancellationToken.None);
        resultados.Should().ContainKey(_tenantX.Id).WhoseValue.Caducados.Should().Be(1);
        (await ContarAsync(arnes, _tenantX.Id, RecalcularCumplimientoInbound.TipoEstable)).Should().Be(0);

        fallar = false;
        (await servicio.ProcesarAsync(CancellationToken.None)).Should().BeEmpty("la pasada de caducidades ya terminó");
        (await ContarAsync(arnes, _tenantX.Id, RecalcularCumplimientoInbound.TipoEstable)).Should().Be(1);
        (await ContarAsync(arnes, _tenantX.Id, DocumentoCaducado.TipoEstable)).Should().Be(1);
    }

    // ── Arnés ────────────────────────────────────────────────────────────────

    private CaducidadesInboundHostedService Servicio(ArnesDeArranqueRuntime arnes) =>
        new(arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), eleccionLider: null!, _reloj,
            NullLogger<CaducidadesInboundHostedService>.Instance);

    private async Task<ArnesDeArranqueRuntime> CrearArnesAsync(bool conDocumentoQueVenceHoy = false,
        Action<IServiceCollection>? configurar = null, int requisitosExtraDeX = 0, Guid? trabajadorDeX = null)
    {
        var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: s =>
        {
            // Composición a mano que copia los registros del servicio de InfrastructureServiceCollectionExtensions (sin el
            // HostedService) y los lectores que usa; no ejecuta aquel registro: si cambia, esto no se entera.
            s.AddSingleton<TimeProvider>(_reloj);
            s.AddScoped<IBandejaSalidaEventos, BandejaSalidaEventos>();
            s.AddScoped<IClavesDeBandejaSalida, ClavesDeBandejaSalida>();
            s.AddScoped<EmisorCaducidadesInbound>();
            s.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IConfiguracionInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IContratosAccesoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IEvidenciasInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IPlantillasRequisitosQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<ITiposDocumentoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            configurar?.Invoke(s);
        });

        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using (var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental()))
        {
            propietario.Tenants.AddRange(_tenantX, _tenantY, _tenantZ, _tec);
            await propietario.SaveChangesAsync();
        }

        await SembrarAsync(arnes, _tenantX.Id, ModoCadena.Activa, conDocumentoQueVenceHoy, requisitosExtraDeX, trabajadorDeX);
        await SembrarAsync(arnes, _tenantY.Id, ModoCadena.SoloProponer, conDocumentoQueVenceHoy);
        await SembrarAsync(arnes, _tenantZ.Id, ModoCadena.Apagada, conDocumentoQueVenceHoy);
        return arnes;
    }

    /// <summary>
    /// Un Tenant TCE con un Centro, un contrato de acceso vinculado y dos requisitos de la Empresa contratista: un seguro ya
    /// caducado y una póliza que vence dentro de 30 días. Se siembra como lo haría el Tenant, bajo su RLS.
    /// </summary>
    private async Task SembrarAsync(ArnesDeArranqueRuntime arnes, Guid tenantId, ModoCadena modo, bool conDocumentoQueVenceHoy,
        int requisitosExtra = 0, Guid? trabajador = null)
    {
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        var cliente = Empresa.CrearComoCliente("Cliente empresarial de prueba", "B10380186", false, null, null);
        var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Nave de prueba");
        contexto.Centros.Add(centro);
        // Sin datos personales, de forma explícita: el constructor de TipoDocumento supone por omisión CategoriaEspecialSalud
        // (falla cerrado), y un tipo que revela salud no emite ningún hecho (art. 9 RGPD, EmisorCaducidadesInbound).
        var seguro = TipoSinSalud("Seguro de responsabilidad civil", 0);
        var poliza = TipoSinSalud("Póliza de accidentes", 1);
        var adicionales = Enumerable.Range(0, requisitosExtra)
            .Select(i => TipoSinSalud($"Documento adicional {i + 1}", i + 3)).ToList();
        contexto.TiposDocumento.AddRange(seguro, poliza);
        contexto.TiposDocumento.AddRange(adicionales);
        await contexto.SaveChangesAsync();

        var atributos = new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
            DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        plantilla.AnadirRequisito(seguro, null, atributos);
        plantilla.AnadirRequisito(poliza, null, atributos);
        foreach (var adicional in adicionales)
            plantilla.AnadirRequisito(adicional, null, atributos);
        TipoDocumento? licencia = null;
        if (conDocumentoQueVenceHoy)
        {
            licencia = TipoSinSalud("Licencia de actividad", 2);
            contexto.TiposDocumento.Add(licencia);
            await contexto.SaveChangesAsync();
            plantilla.AnadirRequisito(licencia, null, atributos);
        }

        TipoDocumento? formacion = null;
        if (trabajador is not null)
        {
            formacion = new TipoDocumento("Formación PRL", null, false, 3, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            contexto.TiposDocumento.Add(formacion);
            await contexto.SaveChangesAsync();
            plantilla.AnadirRequisito(formacion, null, atributos);
        }
        contexto.PlantillasRequisitos.Add(plantilla);

        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, Hoy.AddDays(-10), null, null);
        contrato.VincularTenantContratista(_tec.Id);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();

        void Dar(TipoDocumento tipo, DateOnly vence, Guid? trabajadorId = null) => contexto.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, _tec.Id, Guid.NewGuid(), Guid.NewGuid()),
            tipo.Id, trabajadorId is null ? new EvidenciaInbound.Sujeto(null, "Montajes Moncayo S.L.", null)
                : new EvidenciaInbound.Sujeto(trabajadorId, "Pilar", "12345678Z"), new DateOnly(2026, 1, 1), vence,
            soloConclusionAptitud: false, null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            _usuario, Ahora.UtcDateTime));
        Dar(seguro, Hoy.AddDays(-3));
        Dar(poliza, Hoy.AddDays(30));
        foreach (var adicional in adicionales)
            Dar(adicional, Hoy.AddDays(-3));
        if (licencia is not null)
            Dar(licencia, Hoy);
        if (formacion is not null)
            Dar(formacion, Hoy.AddDays(-2), trabajador);

        // La fila de configuración solo existe con versión >= 1 (CK_ConfiguracionesInboundTenant_VersionPositiva): un cambio al
        // mismo modo que el de por omisión (Apagada) no sube la versión, y la fila de versión 0 no se puede guardar. Un Tenant con
        // la cadena apagada de forma explícita es, como en producción, uno que la encendió y la volvió a apagar (versión 2).
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        if (modo == ConfiguracionInboundTenant.ModoCadenaPorOmision)
            configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuario, Ahora.UtcDateTime);
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, modo, _usuario, Ahora.UtcDateTime);
        configuracion.NumeroVersion.Should().BeGreaterThanOrEqualTo(1, "la fila de versión 0 no se puede guardar");
        contexto.ConfiguracionesInboundTenant.Add(configuracion);
        await contexto.SaveChangesAsync();

        _contratoPorTenant[tenantId] = contrato.Id;
    }

    private static TipoDocumento TipoSinSalud(string nombre, int orden)
    {
        var tipo = new TipoDocumento(nombre, null, false, orden, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        tipo.RevelaSalud.Should().BeFalse("con un tipo que revela salud el emisor no emite nada y el test no probaría la emisión");
        return tipo;
    }

    private static async Task<long> ContarAsync(ArnesDeArranqueRuntime arnes, Guid? tenantId, string? tipo)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT count(*) FROM "EventosBandejaSalida"
            WHERE (@t::uuid IS NULL OR "TenantId" = @t) AND (CASE WHEN @tipo::text IS NULL THEN "Tipo" LIKE 'Inbound.Documento%' ELSE "Tipo" = @tipo END)
            """, conexion);
        orden.Parameters.AddWithValue("t", (object?)tenantId ?? DBNull.Value);
        orden.Parameters.AddWithValue("tipo", (object?)tipo ?? DBNull.Value);
        return (long)(await orden.ExecuteScalarAsync())!;
    }

    private static async Task<List<Guid>> AgregadosAsync(ArnesDeArranqueRuntime arnes, Guid tenantId)
    {
        await using var conexion = new NpgsqlConnection(arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """SELECT "AgregadoId" FROM "EventosBandejaSalida" WHERE "TenantId" = @t AND "Tipo" LIKE 'Inbound.Documento%'""", conexion);
        orden.Parameters.AddWithValue("t", tenantId);
        var agregados = new List<Guid>();
        await using var lector = await orden.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            agregados.Add(lector.GetGuid(0));
        return agregados;
    }

    private static async Task<List<EventoBandejaSalida>> EventosAsync(ArnesDeArranqueRuntime arnes, Guid tenantId, string? tipo = null)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        return await propietario.EventosBandejaSalida.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.TenantId == tenantId && (tipo == null ? e.Tipo.StartsWith("Inbound.Documento") : e.Tipo == tipo))
            .ToListAsync();
    }

    // Hace que la pasada del Tenant propietario sano deba continuar después del fallo del primero.
    private sealed class CatalogoConPrimero(ITenantsQueryContext contexto, Guid primero) : ITenantsQueryContext
    {
        public IQueryable<Tenant> Tenants => contexto.Tenants.OrderBy(t => t.Id == primero ? 0 : 1);
        public IQueryable<DelegacionTenant> DelegacionesTenant => contexto.DelegacionesTenant;
        public IQueryable<AsignacionOperadorDelegado> AsignacionesOperadorDelegado => contexto.AsignacionesOperadorDelegado;
        public IQueryable<RegistroActividadSoporte> RegistrosActividadSoporte => contexto.RegistrosActividadSoporte;
    }

    private sealed class UnidadConFallo(CaeManagerDbContext contexto, Func<bool> fallar) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            fallar() ? throw new InvalidOperationException("Fallo simulado en el segundo lote") : contexto.SaveChangesAsync(cancellationToken);
    }

    private sealed class ClavesConObservador(ClavesDeBandejaSalida reales, Action<string> observar) : IClavesDeBandejaSalida
    {
        public Task<IReadOnlySet<string>> YaRegistradasAsync(
            string tipo, IReadOnlyCollection<string> claves, CancellationToken cancellationToken)
        {
            observar(tipo);
            return reales.YaRegistradasAsync(tipo, claves, cancellationToken);
        }
    }

    private sealed class RelojFijo(DateTimeOffset inicio) : TimeProvider
    {
        private DateTimeOffset _ahora = inicio;

        public Channel<(TimeSpan Espera, Action Vencer)> Esperas { get; } = Channel.CreateUnbounded<(TimeSpan, Action)>();

        public void Avanzar(TimeSpan intervalo) => _ahora += intervalo;

        public override DateTimeOffset GetUtcNow() => _ahora;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Esperas.Writer.TryWrite((dueTime, () => callback(state)));
            return new TemporizadorManual();
        }

        private sealed class TemporizadorManual : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
