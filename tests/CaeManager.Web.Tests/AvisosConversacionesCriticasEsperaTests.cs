using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El aviso de una conversación Crítica que no se puede entregar se reintenta cada vez más espaciado, con un tope de 15
/// minutos, y acaba en una alerta a la guardia. Reloj simulado y SQLite; la misma ruta con el rol de runtime y la RLS está en
/// <c>AvisosCriticosBajoRlsTests</c>.
/// </summary>
public class AvisosConversacionesCriticasEsperaTests : HiloReasignadoEnOtroCircuito
{
    private const string CorreoPersonal = "persona@ejemplo.test";

    private readonly RelojManual _reloj = new();
    private readonly AlertaAnotada _alerta = new();
    private readonly ContextoDePrueba _contexto = new();
    private readonly RegistroQueCapturaTodo<AvisosConversacionesCriticasHostedService> _registro = new();
    private bool _fallaLaLectura;
    private Guid? _otroTenantConPlazoAgotado;

    [Theory]
    [InlineData(60.0)]
    [InlineData(59.9)] // Un ciclo que llega un instante antes no pierde su turno.
    public async Task La_espera_crece_y_topa_en_quince_minutos(double segundosPorCiclo)
    {
        await MarcarCriticaAsync();
        _contexto.Fallo = SinDestinatarios();
        using var servicio = CrearServicio();

        var conIntento = await CorrerCiclosAsync(servicio, 46, TimeSpan.FromSeconds(segundosPorCiclo));

        conIntento.Should().Equal(0, 1, 3, 7, 15, 30, 45);
    }

    [Fact]
    public async Task La_guardia_recibe_una_alerta_al_dia_por_conversacion_sin_datos_personales()
    {
        await MarcarCriticaAsync();
        _contexto.Fallo = SinDestinatarios();
        using var servicio = CrearServicio();

        await CorrerCiclosAsync(servicio, 15);
        _alerta.Emitidas.Should().BeEmpty("solo ha fallado cuatro veces");

        await CorrerCiclosAsync(servicio, 60);
        var (mensaje, nivel) = _alerta.Emitidas.Should().ContainSingle().Which;
        nivel.Should().Be(NivelAlertaOperativa.Aviso);
        mensaje.Should().Contain(_tenant.ToString()).And.Contain(_conversacionId.ToString())
            .And.NotContainAny(CorreoPersonal, "Documentación", "destinatarios");
        _registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);

        _reloj.Avanzar(TimeSpan.FromHours(10)); // Ya es el día siguiente en Madrid.
        await CorrerCiclosAsync(servicio, 30);
        _alerta.Emitidas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Una_conversacion_sin_Operador_CAE_resuelto_tambien_cuenta_como_fallo()
    {
        await MarcarCriticaAsync();
        _contexto.Operacion = null;
        using var servicio = CrearServicio();

        (await CorrerCiclosAsync(servicio, 16)).Should().Equal(0, 1, 3, 7, 15);

        _alerta.Emitidas.Should().ContainSingle();
        _registro.Entradas.Where(e => e.Nivel == LogLevel.Warning).Should().HaveCount(5)
            .And.OnlyContain(e => e.Contenido.Contains($"ConversacionId={_conversacionId}") && e.Contenido.Contains($"TenantId={_tenant}"));
    }

    [Fact]
    public async Task Un_evento_nuevo_empieza_de_cero_sin_repetir_la_alerta_del_dia()
    {
        await MarcarCriticaAsync();
        _contexto.Fallo = SinDestinatarios();
        using var servicio = CrearServicio();
        await CorrerCiclosAsync(servicio, 16);

        await MarcarCriticaAsync();

        (await CorrerCiclosAsync(servicio, 16)).Should().Equal(0, 1, 3, 7, 15);
        _alerta.Emitidas.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_entregarse_se_olvida_lo_anterior(bool laEntregaEsteServicio)
    {
        await MarcarCriticaAsync();
        _contexto.Fallo = SinDestinatarios();
        using var servicio = CrearServicio();
        await CorrerCiclosAsync(servicio, 16);

        if (laEntregaEsteServicio)
            _contexto.AlEntregar = ConfirmarAsync;
        else
            await ConfirmarAsync();
        _contexto.Fallo = null;
        _reloj.Avanzar(TimeSpan.FromMinutes(15));
        (await CorrerCiclosAsync(servicio, 3)).Should().Equal(laEntregaEsteServicio ? new[] { 0 } : Array.Empty<int>());

        // Otro incidente del mismo día: vuelve a contar desde cero y puede volver a alertar.
        await MarcarCriticaAsync();
        _contexto.Fallo = SinDestinatarios();
        (await CorrerCiclosAsync(servicio, 16)).Should().Equal(0, 1, 3, 7, 15);
        _alerta.Emitidas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Si_falla_la_lectura_de_los_pendientes_se_conservan_las_esperas()
    {
        await MarcarCriticaAsync();
        _contexto.Fallo = SinDestinatarios();
        using var servicio = CrearServicio();
        (await CorrerCiclosAsync(servicio, 2)).Should().Equal(0, 1);

        _fallaLaLectura = true;
        (await CorrerCiclosAsync(servicio, 1)).Should().BeEmpty();
        _fallaLaLectura = false;

        // Minutos 3 a 7: sin la memoria, el segundo intento sería ya en el minuto 4.
        (await CorrerCiclosAsync(servicio, 5)).Should().Equal(0, 4);
    }

    [Fact]
    public async Task Un_plazo_agotado_al_leer_un_Tenant_no_deja_sin_aviso_al_siguiente()
    {
        await MarcarCriticaAsync();
        _otroTenantConPlazoAgotado = Guid.NewGuid();
        using var servicio = CrearServicio();

        await servicio.ProcesarAsync(CancellationToken.None);

        _registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning)
            .Which.Contenido.Should().Contain($"TenantId={_otroTenantConPlazoAgotado}");
        _contexto.Intentos.Should().Be(1);
    }

    [Fact]
    public async Task Una_parada_del_servicio_no_cuenta_como_fallo_y_un_plazo_agotado_si()
    {
        await MarcarCriticaAsync();
        using var servicio = CrearServicio();
        using var parada = new CancellationTokenSource();
        _contexto.AlEntregar = () =>
        {
            parada.Cancel();
            return Task.FromCanceled(parada.Token);
        };
        await FluentActions.Awaiting(() => servicio.ProcesarAsync(parada.Token)).Should().ThrowAsync<OperationCanceledException>();

        _contexto.AlEntregar = null;
        _contexto.Fallo = new TaskCanceledException("plazo agotado");
        await servicio.ProcesarAsync(CancellationToken.None);
        _contexto.Intentos.Should().Be(2, "la parada no deja espera");

        await servicio.ProcesarAsync(CancellationToken.None);
        _contexto.Intentos.Should().Be(2, "el plazo agotado sí");
    }

    /// <summary>Los ciclos, contados desde cero en esta llamada, en los que se intentó entregar el aviso.</summary>
    private async Task<List<int>> CorrerCiclosAsync(
        AvisosConversacionesCriticasHostedService servicio, int ciclos, TimeSpan? periodo = null)
    {
        var conIntento = new List<int>();
        for (var ciclo = 0; ciclo < ciclos; ciclo++)
        {
            var antes = _contexto.Intentos;
            await servicio.ProcesarAsync(CancellationToken.None);
            if (_contexto.Intentos > antes) conIntento.Add(ciclo);
            _reloj.Avanzar(periodo ?? TimeSpan.FromMinutes(1));
        }
        return conIntento;
    }

    private AvisosConversacionesCriticasHostedService CrearServicio()
    {
        var tenants = new TenantsQueryContextFalso();
        foreach (var id in new[] { _otroTenantConPlazoAgotado, _tenant }.OfType<Guid>())
        {
            var tenant = new Tenant("Tenant propietario de prueba");
            typeof(Tenant).GetProperty(nameof(Tenant.Id))!.SetValue(tenant, id);
            tenants.ListaTenants.Add(tenant);
        }

        var servicios = new ServiceCollection()
            .AddSingleton<ITenantsQueryContext>(tenants)
            .AddSingleton<IContextoOperativoConversacionService>(_contexto)
            .AddScoped(_ => _fallaLaLectura
                ? throw new IOException("sin conexión")
                : _otroTenantConPlazoAgotado is { } agotado && AmbitoTenantExplicito.TenantIdActual == agotado
                ? throw new TaskCanceledException("plazo agotado")
                : CrearContexto(new TenantActualAmbiental { TenantId = AmbitoTenantExplicito.TenantIdActual }))
            .BuildServiceProvider();
        return new(servicios.GetRequiredService<IServiceScopeFactory>(), new SinLider(), _reloj, _alerta, _registro);
    }

    /// <summary>Cada llamada crea un evento nuevo, también si la conversación ya era Crítica.</summary>
    private Task MarcarCriticaAsync() => CambiarAsync(c =>
    {
        c.CambiarPrioridad(PrioridadConversacion.Normal);
        c.CambiarPrioridad(PrioridadConversacion.Critica);
    });

    private Task ConfirmarAsync() => CambiarAsync(c => c.ConfirmarAvisoCritica(c.AvisoCriticaPendienteId!.Value));

    private async Task CambiarAsync(Action<Conversacion> cambio)
    {
        await using var otro = CrearContexto(_tenant);
        cambio(await otro.Conversaciones.SingleAsync(c => c.Id == _conversacionId));
        await otro.SaveChangesAsync();
    }

    private static InvalidOperationException SinDestinatarios() => new($"Sin destinatarios para {CorreoPersonal}");

    private sealed class ContextoDePrueba : IContextoOperativoConversacionService
    {
        public int Intentos { get; private set; }
        public OperacionDeConversacion? Operacion { get; set; } = new(Guid.NewGuid(), Guid.NewGuid());
        public Exception? Fallo { get; set; }
        public Func<Task>? AlEntregar { get; set; }

        public Task<OperacionDeConversacion?> ResolverAsync(
            Guid propietarioTenantId, Guid? clienteEmpresarialId, Guid? empresaId, CancellationToken cancellationToken)
        {
            Intentos++;
            return Task.FromResult(Operacion);
        }

        public Task AvisarCriticaAsync(OperacionDeConversacion operacion, Guid eventoId, CancellationToken cancellationToken) =>
            Fallo is not null ? Task.FromException(Fallo) : AlEntregar?.Invoke() ?? Task.CompletedTask;
    }

    private sealed class AlertaAnotada : IAlertaOperativa
    {
        public List<(string Mensaje, NivelAlertaOperativa Nivel)> Emitidas { get; } = [];

        public void Emitir(string mensaje, NivelAlertaOperativa nivel) => Emitidas.Add((mensaje, nivel));
        public void CapturarExcepcion(Exception excepcion) => throw new NotSupportedException();
        public void DejarMigaDePan(string mensaje) => throw new NotSupportedException();
        public IDisposable IniciarAmbitoDeCaptura() => throw new NotSupportedException();
    }

    private sealed class SinLider : IEleccionLiderService
    {
        public Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken) =>
            throw new NotSupportedException("La prueba llama al ciclo directamente.");
    }
}
