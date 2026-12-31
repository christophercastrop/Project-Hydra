using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Validacion;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Inbound.Validacion;

/// <summary>
/// Qué decisiones toma el servicio, con qué usuario las envía y qué hace con las que no se aplican. El comando es un doble que
/// anota cada envío; sus reglas las prueba <c>VeredictosInboundTests</c>, y la aplicación con PostgreSQL y RLS,
/// <c>EvidenciasInboundBajoRuntimeTests</c>.
/// </summary>
public sealed class AplicacionDecisionesInboundHostedServiceTests : IAsyncLifetime
{
    private static readonly string[] Tablas =
        ["Tenants", "AspNetUsers", "AspNetRoles", "AspNetUserRoles", "AspNetUserClaims", "AspNetRoleClaims", "ParametrosSistema", "VeredictosInbound"];

    private static readonly TimeSpan Vencida = VeredictoInbound.VentanaDeshacer + AplicacionDecisionesInboundHostedService.Margen + TimeSpan.FromSeconds(1);

    private const string Sello = "sello-de-la-prueba";
    private const string DeLaCuenta = "";

    private readonly SqliteConnection _conexion = new("Data Source=:memory:;Foreign Keys=False");
    private readonly RelojFijable _reloj = new(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero));
    private readonly Envios _envios = new();
    private readonly IConfigurationRoot _configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Despliegue:Identificador"] = "staging",
        [AplicacionDecisionesEnServidor.Clave] = "true",
        [DisponibilidadColaInicioInbound.Clave] = "true",
    }).Build();
    private ServiceProvider _servicios = null!;
    private AplicacionDecisionesInboundHostedService _servicio = null!;
    private Guid _tenant;
    private Guid _otroTenant;
    private Action? _alCrearContexto;

    public async Task InitializeAsync()
    {
        await _conexion.OpenAsync();
        var servicios = new ServiceCollection();
        servicios.AddValidacionInbound(_configuracion);
        servicios.AddLogging();
        servicios.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        servicios.AddScoped<ITenantActual, TenantActual>();
        servicios.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        servicios.AddSingleton<AuthenticationStateProvider, SinCircuito>();
        servicios.AddScoped<IClienteActivoSeleccionado, ClienteActivoSeleccionado>();
        servicios.AddScoped<ICurrentUserService, CurrentUserService>();
        servicios.AddSingleton<TimeProvider>(_reloj);
        servicios.AddDbContext<CaeManagerDbContext>(o =>
        {
            _alCrearContexto?.Invoke();
            o.UseSqlite(_conexion);
        });
        servicios.AddScoped<ITenantsQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
        servicios.AddScoped<IEstadoOperativoTenant, EstadoOperativoTenant>();
        servicios.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<CaeManagerDbContext>()
            .AddClaimsPrincipalFactory<TenantClaimsPrincipalFactory>();
        servicios.AddScoped<IdentidadParaUnaDecision>();
        servicios.AddScoped<AperturaIdentidadParaUnaDecision>();
        servicios.AddSingleton(_envios);
        servicios.AddScoped<ISender, MediadorQueAnota>();
        _servicios = servicios.BuildServiceProvider(validateScopes: true);
        _servicio = new(_servicios.GetRequiredService<IServiceScopeFactory>(), eleccionLider: null!, _reloj,
            NullLogger<AplicacionDecisionesInboundHostedService>.Instance, _servicios.GetRequiredService<AplicacionDecisionesEnServidor>());

        using var ambito = _servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var guion = db.Database.GenerateCreateScript();
        foreach (var tabla in Tablas)
        {
            var inicio = guion.IndexOf($"CREATE TABLE \"{tabla}\"", StringComparison.Ordinal);
            inicio.Should().BeGreaterThanOrEqualTo(0, $"el guion generado debe incluir la tabla {tabla}");
            // Los CHECK llevan expresiones de PostgreSQL que SQLite no entiende.
            var lineas = guion[inicio..guion.IndexOf("\n);", inicio, StringComparison.Ordinal)].Split('\n')
                .Where(l => !l.TrimStart().StartsWith("CONSTRAINT \"CK_", StringComparison.Ordinal));
            await using var orden = _conexion.CreateCommand();
            orden.CommandText = string.Join('\n', lineas).TrimEnd().TrimEnd(',') + "\n);";
            await orden.ExecuteNonQueryAsync();
        }
        var (propio, otro) = (new Tenant("Tenant propietario de prueba"), new Tenant("Otro Tenant de prueba"));
        db.Tenants.AddRange(propio, otro);
        (_tenant, _otroTenant) = (propio.Id, otro.Id);
        foreach (var rol in Roles.Todos)
            if (!await db.Roles.AnyAsync(r => r.Name == rol))
                db.Roles.Add(new IdentityRole<Guid>(rol) { Id = Guid.NewGuid(), NormalizedName = rol.ToUpperInvariant() });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        _servicio.Dispose();
        await _servicios.DisposeAsync();
        await _conexion.DisposeAsync();
    }

    [Fact]
    public async Task Cada_decision_vencida_se_envia_sola_con_el_usuario_que_la_tomo_y_su_Tenant()
    {
        var (primero, segundo, deOtro) = (await CuentaAsync(_tenant), await CuentaAsync(_tenant), await CuentaAsync(_otroTenant));
        var (a, b, c) = (await DecisionAsync(_tenant, primero), await DecisionAsync(_tenant, segundo), await DecisionAsync(_otroTenant, deOtro));

        await _servicio.ProcesarAsync(default);

        _envios.Lista.Should().BeEquivalentTo(new[]
        {
            new Envio(a, SoloElPedido: true, primero, _tenant),
            new Envio(b, SoloElPedido: true, segundo, _tenant),
            new Envio(c, SoloElPedido: true, deOtro, _otroTenant),
        });
        AmbitoTenantExplicito.TenantIdActual.Should().BeNull("el Tenant de la última no queda puesto");
    }

    [Theory]
    [InlineData(AplicacionDecisionesEnServidor.Clave, null)]
    [InlineData(AplicacionDecisionesEnServidor.Clave, "false")]
    [InlineData(AplicacionDecisionesEnServidor.Clave, "invalida")]
    [InlineData(DisponibilidadColaInicioInbound.Clave, null)]
    [InlineData(DisponibilidadColaInicioInbound.Clave, "false")]
    public async Task Sin_las_dos_claves_encendidas_no_se_envia_nada(string clave, string? valor)
    {
        await DecisionAsync(_tenant, await CuentaAsync(_tenant));
        _configuracion[clave] = valor;

        await _servicio.ProcesarAsync(default);
        _envios.Lista.Should().BeEmpty();

        _configuracion[clave] = "true";
        await _servicio.ProcesarAsync(default);
        _envios.Lista.Should().ContainSingle("control: al encenderla, sin reiniciar, sí");
    }

    [Fact]
    public async Task En_staging_el_servicio_arranca_y_el_lider_aplica_la_decision_vencida()
    {
        AplicacionDecisionesEnServidor.Completa.Should().BeTrue();
        var id = await DecisionAsync(_tenant, await CuentaAsync(_tenant));
        var lider = new SiempreLider();
        using var servicio = new AplicacionDecisionesInboundHostedService(_servicios.GetRequiredService<IServiceScopeFactory>(), lider, _reloj,
            NullLogger<AplicacionDecisionesInboundHostedService>.Instance, _servicios.GetRequiredService<AplicacionDecisionesEnServidor>());

        await servicio.StartAsync(default);
        await Task.WhenAny(servicio.ExecuteTask!, lider.PrimerCiclo.Task).WaitAsync(TimeSpan.FromSeconds(30));
        await servicio.StopAsync(default);

        lider.PrimerCiclo.Task.IsCompletedSuccessfully.Should().BeTrue();
        _envios.Lista.Should().ContainSingle().Which.DecisionId.Should().Be(id);
    }

    [Theory]
    [InlineData("produccion")]
    [InlineData(null)]
    [InlineData("desconocido")]
    public async Task Fuera_de_staging_ni_con_ambas_claves_se_aplica_o_se_promete(string? despliegue)
    {
        await DecisionAsync(_tenant, await CuentaAsync(_tenant));
        _configuracion["Despliegue:Identificador"] = despliegue;
        using var servicios = new ServiceCollection().AddValidacionInbound(_configuracion).BuildServiceProvider();
        var opciones = servicios.GetRequiredService<IOptions<OpcionesValidacionInbound>>().Value;
        var lider = new SiempreLider();
        using var servicio = new AplicacionDecisionesInboundHostedService(_servicios.GetRequiredService<IServiceScopeFactory>(),
            lider, _reloj, NullLogger<AplicacionDecisionesInboundHostedService>.Instance,
            servicios.GetRequiredService<AplicacionDecisionesEnServidor>());

        await servicio.StartAsync(default);
        await servicio.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        await servicio.StopAsync(default);
        lider.PrimerCiclo.Task.IsCompleted.Should().BeFalse();
        await servicio.ProcesarAsync(default);
        _envios.Lista.Should().BeEmpty();
        (opciones.Habilitado, opciones.AplicarEnServidor).Should().Be((true, false));

        _configuracion["Despliegue:Identificador"] = "staging";
        await servicio.ProcesarAsync(default);
        _envios.Lista.Should().BeEmpty("una recarga no convierte en staging una ranura que arrancó fuera");
        opciones.AplicarEnServidor.Should().BeFalse();
    }

    [Theory]
    [InlineData(AplicacionDecisionesEnServidor.Clave, "false", "true")]
    [InlineData("Despliegue:Identificador", "produccion", "staging")]
    public async Task Apagar_entre_dos_decisiones_del_mismo_lote_para_el_servidor_y_actualiza_la_pantalla_abierta(
        string clave, string apagado, string encendido)
    {
        var autor = await CuentaAsync(_tenant);
        var primera = await DecisionAsync(_tenant, autor, Vencida + TimeSpan.FromMinutes(1));
        var segunda = await DecisionAsync(_tenant, autor);
        var opciones = _servicios.GetRequiredService<IOptions<OpcionesValidacionInbound>>().Value;
        opciones.AplicarEnServidor.Should().BeTrue();
        _envios.AlEnviar = () => _configuracion[clave] = apagado;

        await _servicio.ProcesarAsync(default);
        await _servicio.ProcesarAsync(default);

        _envios.Lista.Select(e => e.DecisionId).Should().Equal(primera);
        opciones.AplicarEnServidor.Should().BeFalse();
        opciones.Habilitado.Should().BeTrue();
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await db.VeredictosInbound.SingleAsync(v => v.Id == segunda)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        _configuracion[clave] = encendido;
        opciones.AplicarEnServidor.Should().BeTrue();
    }

    [Fact]
    public async Task Tras_fallar_el_primer_Tenant_propietario_se_aplica_el_segundo_y_se_restaura_el_ambito()
    {
        var a = await CuentaAsync(_tenant);
        var b = await CuentaAsync(_otroTenant);
        var primera = await DecisionAsync(_tenant, a);
        var segunda = await DecisionAsync(_otroTenant, b);
        var previo = Guid.NewGuid();
        using var exterior = AmbitoTenantExplicito.Establecer(previo);
        Guid? fallido = null;
        _alCrearContexto = () =>
        {
            // El catálogo no promete un orden. Fallar al abrir la primera lectura de pendientes, antes del envío.
            var actual = AmbitoTenantExplicito.TenantIdActual;
            if (fallido is null && (actual == _tenant || actual == _otroTenant))
            {
                fallido = actual;
                throw new IOException("No se pudieron leer las decisiones.");
            }
        };

        await _servicio.ProcesarAsync(default);

        fallido.Should().NotBeNull();
        _envios.Lista.Should().Equal(fallido == _tenant ? new Envio(segunda, true, b, _otroTenant) : new Envio(primera, true, a, _tenant));
        AmbitoTenantExplicito.TenantIdActual.Should().Be(previo);
        _envios.Lista.Clear();
        _alCrearContexto = null;
        await _servicio.ProcesarAsync(default);
        _envios.Lista.Should().BeEquivalentTo(new[] { new Envio(primera, true, a, _tenant), new Envio(segunda, true, b, _otroTenant) });
    }

    [Theory]
    [InlineData("en plazo")]
    [InlineData("recién vencida")]
    [InlineData("rechazo")]
    [InlineData("deshecha")]
    [InlineData("de un autor de otro Tenant")]
    [InlineData("de un autor desactivado")]
    [InlineData("sin sello")]
    [InlineData("con un sello que ya no es el de la cuenta")]
    public async Task No_se_envia_lo_que_no_le_toca(string caso)
    {
        var autor = await CuentaAsync(caso == "de un autor de otro Tenant" ? _otroTenant : _tenant,
            caso == "de un autor desactivado" ? c => c.Desactivar() : null);
        var hace = caso switch
        {
            "en plazo" => VeredictoInbound.VentanaDeshacer - TimeSpan.FromSeconds(1),
            // La pantalla abierta la aplica en este margen.
            "recién vencida" => VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1),
            _ => Vencida,
        };
        await DecisionAsync(_tenant, autor, hace, rechazo: caso == "rechazo", deshecha: caso == "deshecha",
            huellaSello: caso == "sin sello" ? null
                : HuellaSelloSeguridad.De(caso == "con un sello que ya no es el de la cuenta" ? "sello-anterior" : Sello));

        await _servicio.ProcesarAsync(default);

        _envios.Lista.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_se_suspende_el_Tenant_propietario_durante_la_espera_no_se_envia_hasta_la_reactivacion()
    {
        var decision = await DecisionAsync(_tenant, await CuentaAsync(_tenant));
        var vencimiento = _reloj.GetUtcNow().UtcDateTime - Vencida + VeredictoInbound.VentanaDeshacer;
        var registro = new RegistroDeAplazamientos();
        using var servicio = new AplicacionDecisionesInboundHostedService(_servicios.GetRequiredService<IServiceScopeFactory>(),
            eleccionLider: null!, _reloj, registro, _servicios.GetRequiredService<AplicacionDecisionesEnServidor>());
        _envios.NoSeAplica.Add(decision);
        await servicio.ProcesarAsync(default);
        _envios.Lista.Should().ContainSingle();
        registro.Comprobar(decision, _tenant, vencimiento, 1, 5, "sin efecto");

        using var ambito = _servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var propietario = await db.Tenants.SingleAsync(t => t.Id == _tenant);
        propietario.Suspender();
        await db.SaveChangesAsync();
        _envios.NoSeAplica.Remove(decision);
        _reloj.Avanzar(TimeSpan.FromMinutes(5));
        await servicio.ProcesarAsync(default);
        _envios.Lista.Should().ContainSingle("la autoridad se vuelve a comprobar al reintentar");
        registro.Comprobar(decision, _tenant, vencimiento, 2, 10, "quien la tomó ya no puede actuar");

        propietario.Reactivar();
        await db.SaveChangesAsync();
        _reloj.Avanzar(TimeSpan.FromMinutes(10));
        await servicio.ProcesarAsync(default);
        _envios.Lista.Should().HaveCount(2);
        _envios.Lista.Last().DecisionId.Should().Be(decision);
    }

    private sealed class RegistroDeAplazamientos : ILogger<AplicacionDecisionesInboundHostedService>
    {
        private readonly List<Dictionary<string, object?>> _avisos = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && state is IEnumerable<KeyValuePair<string, object?>> campos)
                _avisos.Add(campos.ToDictionary(c => c.Key, c => c.Value));
        }

        public void Comprobar(Guid decision, Guid propietario, DateTime vencimiento, int intento, double minutos, string motivo)
        {
            _avisos.Should().HaveCount(intento);
            var aviso = _avisos[^1];
            aviso["DecisionId"].Should().Be(decision);
            aviso["TenantId"].Should().Be(propietario);
            aviso["VencidaDesdeUtc"].Should().Be(vencimiento);
            aviso["Intento"].Should().Be(intento);
            aviso["Minutos"].Should().Be(minutos);
            aviso["Motivo"].Should().Be(motivo);
        }
    }

    [Fact]
    public async Task La_que_no_se_aplica_espera_cada_vez_mas_y_se_vuelve_a_probar()
    {
        var decision = await DecisionAsync(_tenant, await CuentaAsync(_tenant));
        _envios.NoSeAplica.Add(decision);

        foreach (var intento in new[] { 1, 2, 3 })
        {
            await _servicio.ProcesarAsync(default);
            _envios.Lista.Should().HaveCount(intento);
            _reloj.Avanzar(AplicacionDecisionesInboundHostedService.EsperaTrasIntentos(intento) - TimeSpan.FromSeconds(1));
            await _servicio.ProcesarAsync(default);
            _envios.Lista.Should().HaveCount(intento, "todavía espera");
            _reloj.Avanzar(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public void La_espera_se_dobla_y_acaba_en_dos_intentos_al_dia()
    {
        new[] { 1, 2, 3, 8, 9, 50 }.Select(AplicacionDecisionesInboundHostedService.EsperaTrasIntentos).Should().Equal(
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(640),
            TimeSpan.FromHours(12), TimeSpan.FromHours(12));
    }

    [Fact]
    public async Task Con_el_tope_lleno_de_decisiones_que_no_se_aplican_la_siguiente_entra_en_el_ciclo_siguiente()
    {
        var autor = await CuentaAsync(_tenant);
        for (var i = 0; i < AplicacionDecisionesInboundHostedService.MaximoPorTenant; i++)
            _envios.NoSeAplica.Add(await DecisionAsync(_tenant, autor, Vencida + TimeSpan.FromMinutes(1)));
        var ultima = await DecisionAsync(_tenant, autor);

        await _servicio.ProcesarAsync(default);
        _envios.Lista.Should().HaveCount(AplicacionDecisionesInboundHostedService.MaximoPorTenant).And.NotContain(e => e.DecisionId == ultima);

        _envios.Lista.Clear();
        await _servicio.ProcesarAsync(default);
        _envios.Lista.Should().ContainSingle().Which.DecisionId.Should().Be(ultima);
    }

    [Fact]
    public async Task Un_fallo_al_aplicar_una_no_corta_las_demas_ni_se_repite_en_cada_ciclo()
    {
        var autor = await CuentaAsync(_tenant);
        var rota = await DecisionAsync(_tenant, autor, Vencida + TimeSpan.FromMinutes(1));
        var siguiente = await DecisionAsync(_tenant, autor);
        _envios.Falla.Add(rota);

        await _servicio.ProcesarAsync(default);
        _envios.Lista.Select(e => e.DecisionId).Should().Equal(rota, siguiente);

        _envios.Lista.Clear();
        await _servicio.ProcesarAsync(default);
        _envios.Lista.Should().NotContain(e => e.DecisionId == rota);
    }

    /// <summary>Las que no tienen sello no se piden: no ocupan el tope de cada ciclo.</summary>
    [Fact]
    public async Task Las_decisiones_sin_sello_no_ocupan_el_tope_del_ciclo()
    {
        var autor = await CuentaAsync(_tenant);
        for (var i = 0; i < AplicacionDecisionesInboundHostedService.MaximoPorTenant; i++)
            await DecisionAsync(_tenant, autor, Vencida + TimeSpan.FromMinutes(1), huellaSello: null);
        var conSello = await DecisionAsync(_tenant, autor);

        await _servicio.ProcesarAsync(default);

        _envios.Lista.Should().ContainSingle().Which.DecisionId.Should().Be(conSello);
    }

    /// <summary>
    /// La marca de ausencia es token de concurrencia: quien descarta con la que leyó no escribe si otro contexto la borró, y quien
    /// propuso una ausencia no la confirma si otro la tocó.
    /// </summary>
    [Theory]
    [InlineData("descartar")]
    [InlineData("confirmar")]
    public async Task Con_la_marca_de_ausencia_cambiada_por_otro_contexto_no_se_escribe(string paso)
    {
        var id = await DecisionAsync(_tenant, await CuentaAsync(_tenant));
        var ahora = _reloj.GetUtcNow().UtcDateTime;
        await EnOtroContextoAsync(v =>
        {
            if (paso == "descartar")
                v.AnotarOriginalAusente(ahora);
            else
                v.ProponerOriginalAusente(ahora);
        });
        using var tenant = AmbitoTenantExplicito.Establecer(_tenant);
        using var ambito = _servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var leido = await db.VeredictosInbound.SingleAsync(v => v.Id == id);
        await EnOtroContextoAsync(v => v.AnotarOriginalPresente());

        if (paso == "descartar")
            leido.Descartar(ahora);
        else
            leido.AnotarOriginalAusente(ahora);
        var guardar = () => db.SaveChangesAsync();

        var conflicto = (await guardar.Should().ThrowAsync<DbUpdateConcurrencyException>()).Which;
        conflicto.Entries.Should().ContainSingle().Which.Entity.Should().BeSameAs(leido);
        await EnOtroContextoAsync(v =>
        {
            v.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
            v.OriginalFaltaDesdeUtc.Should().BeNull();
        });

        async Task EnOtroContextoAsync(Action<VeredictoInbound> hacer)
        {
            using var suTenant = AmbitoTenantExplicito.Establecer(_tenant);
            using var otro = _servicios.CreateScope();
            var suDb = otro.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            hacer(await suDb.VeredictosInbound.SingleAsync(v => v.Id == id));
            await suDb.SaveChangesAsync();
        }
    }

    private async Task<Guid> CuentaAsync(Guid tenant, Action<ApplicationUser>? preparar = null)
    {
        var correo = $"{Guid.NewGuid():N}@decision.local";
        var cuenta = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = correo,
            NormalizedUserName = correo.ToUpperInvariant(),
            Email = correo,
            NormalizedEmail = correo.ToUpperInvariant(),
            SecurityStamp = Guid.NewGuid().ToString(),
            TenantId = tenant,
        };
        preparar?.Invoke(cuenta);
        // Desactivar rota el sello: se deja el de siempre para que cada caso mida su condición y no el sello.
        cuenta.SecurityStamp = Sello;
        using var ambito = _servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        db.Users.Add(cuenta);
        db.UserRoles.Add(new() { UserId = cuenta.Id, RoleId = await db.Roles.Where(r => r.Name == Roles.GestorCae).Select(r => r.Id).SingleAsync() });
        await db.SaveChangesAsync();
        return cuenta.Id;
    }

    /// <summary>Sin <paramref name="huellaSello"/>, con la del sello de las cuentas; <c>null</c>, sin sello.</summary>
    private async Task<Guid> DecisionAsync(Guid tenant, Guid autor, TimeSpan? hace = null, bool rechazo = false, bool deshecha = false,
        string? huellaSello = DeLaCuenta)
    {
        if (huellaSello == DeLaCuenta)
            huellaSello = HuellaSelloSeguridad.De(Sello);
        var registrada = _reloj.GetUtcNow().UtcDateTime - (hace ?? Vencida);
        var objeto = new VeredictoInbound.Objeto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new string('a', 64), Guid.NewGuid(),
            new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1));
        var decision = rechazo
            ? VeredictoInbound.Rechazar(objeto, ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Ilegible, "No se lee.", autor, registrada,
                selloAutorSha256: huellaSello)
            : VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, autor, registrada, selloAutorSha256: huellaSello);
        if (deshecha)
            decision.Deshacer(autor, registrada.AddSeconds(1));
        using var ambito = _servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        db.Add(decision).Property(d => d.TenantId).CurrentValue = tenant;
        await db.SaveChangesAsync();
        return decision.Id;
    }

    private sealed record Envio(Guid? DecisionId, bool SoloElPedido, Guid? UsuarioId, Guid? TenantId);

    private sealed class Envios
    {
        public Action? AlEnviar { get; set; }
        public List<Envio> Lista { get; } = [];
        public HashSet<Guid> NoSeAplica { get; } = [];
        public HashSet<Guid> Falla { get; } = [];
    }

    private sealed class MediadorQueAnota(Envios envios, ICurrentUserService usuario, ITenantActual tenant) : ISender
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            var comando = request.Should().BeOfType<MaterializarVeredictosInboundCommand>().Subject;
            var id = comando.VeredictoId!.Value;
            envios.Lista.Add(new(id, comando.SoloElPedido, await usuario.ObtenerUsuarioActualIdAsync(), tenant.TenantId));
            envios.AlEnviar?.Invoke();
            if (envios.Falla.Contains(id))
                throw new IOException("El almacén no responde.");
            return (TResponse)(object)Result.Exito(envios.NoSeAplica.Contains(id) ? 0 : 1);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class SiempreLider : IEleccionLiderService
    {
        public TaskCompletionSource PrimerCiclo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IntentarEjecutarComoLiderAsync(string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            await trabajo(cancellationToken);
            PrimerCiclo.TrySetResult();
            return true;
        }
    }

    private sealed class RelojFijable(DateTimeOffset ahora) : TimeProvider
    {
        private DateTimeOffset _ahora = ahora;

        public void Avanzar(TimeSpan cuanto) => _ahora += cuanto;

        public override DateTimeOffset GetUtcNow() => _ahora;
    }

    /// <summary>Fuera de un circuito, el proveedor de Blazor lanza.</summary>
    private sealed class SinCircuito : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => throw new InvalidOperationException();
    }
}
