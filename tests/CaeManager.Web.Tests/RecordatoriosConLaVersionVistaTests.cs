using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El proceso de fondo no guarda una propuesta ni un descarte de recordatorio decidido con una Conversación que ha cambiado
/// desde que la leyó, y ese choque no afecta a las demás Conversaciones ni a los demás Tenants. Corre sobre SQLite; la misma
/// regla con el rol de runtime y la RLS está en <c>PropuestaRecordatoriosConversacionBajoRlsTests</c>.
/// </summary>
public class RecordatoriosConLaVersionVistaTests : HiloReasignadoEnOtroCircuito
{
    private const string OtroMensaje = "Llega otro mensaje";
    private const string OtroEstado = "Otra persona cambia el estado";
    private const string OtroCliente = "Se asigna a otro Cliente empresarial";

    private static readonly DateTime Ahora = DateTime.UtcNow;

    private readonly RegistroQueCapturaTodo<PropuestaRecordatoriosConversacionHostedService> _registro = new();
    private readonly Guid _otroTenant = Guid.NewGuid();

    /// <summary>
    /// El cambio llega mientras se consulta el calendario del Operador CAE, después de leer la Conversación. Se cambia la
    /// primera que se procesa, sea cual sea, para que siempre queden otras por detrás.
    /// </summary>
    [Theory]
    [InlineData(OtroMensaje, false)]
    [InlineData(OtroEstado, false)]
    [InlineData(OtroCliente, true)]
    public async Task Si_la_Conversacion_cambia_antes_de_guardar_su_propuesta_no_se_guarda_y_las_demas_si(
        string cambio, bool siguePendienteDeProponer)
    {
        var enEspera = await SembrarAsync(_tenant, EnEspera, EnEspera, EnEspera);
        var delOtroTenant = await SembrarAsync(_otroTenant, EnEspera);
        Conversacion? cambiada = null;
        var alConsultarElCalendario = new CalendarioConAviso(async clienteEmpresarialId =>
        {
            if (cambiada is not null)
                return;
            cambiada = enEspera.Single(c => c.ClienteId == clienteEmpresarialId);
            await CambiarAsync(cambiada.Id, cambio);
        });

        await PasarAsync(alConsultarElCalendario);

        cambiada.Should().NotBeNull("control: el cambio ocurre entre la lectura y el guardado");
        var otras = enEspera.Where(c => c.Id != cambiada!.Id).Select(c => c.Id).ToList();
        (await PropuestasAsync(_tenant)).Select(p => p.ConversacionId).Should().BeEquivalentTo(otras);
        (await PropuestasAsync(_otroTenant)).Select(p => p.ConversacionId).Should().Equal(delOtroTenant.Single().Id);
        DebeHaberAplazado(1);

        await PasarAsync();

        (await PropuestasAsync(_tenant)).Select(p => p.ConversacionId).Should().BeEquivalentTo(
            siguePendienteDeProponer ? [.. otras, cambiada!.Id] : otras, "el pase siguiente la evalúa con lo que hay guardado");
    }

    [Theory]
    [InlineData(OtroMensaje)]
    [InlineData(OtroEstado)]
    [InlineData(OtroCliente)]
    public async Task Si_la_Conversacion_cambia_antes_de_guardar_su_descarte_no_se_guarda_y_los_demas_si(string cambio)
    {
        await SembrarAsync(_tenant, EsperaTerminadaConPropuesta, EsperaTerminadaConPropuesta, EsperaTerminadaConPropuesta);
        await SembrarAsync(_otroTenant, EsperaTerminadaConPropuesta);
        Guid? cambiada = null;

        await PasarAsync(delante: new AntesDelPrimerGuardado(async conversacionId =>
        {
            cambiada = conversacionId;
            await CambiarAsync(conversacionId, cambio);
        }));

        cambiada.Should().NotBeNull("control: el cambio ocurre entre la lectura y el guardado");
        var propuestas = await PropuestasAsync(_tenant);
        propuestas.Should().HaveCount(3);
        propuestas.Where(p => p.Estado == EstadoPropuestaRecordatorio.Pendiente).Select(p => p.ConversacionId).Should().Equal(cambiada!.Value);
        (await PropuestasAsync(_otroTenant)).Should().ContainSingle().Which.Estado.Should().Be(EstadoPropuestaRecordatorio.Descartada);
        DebeHaberAplazado(1);

        await PasarAsync();

        (await PropuestasAsync(_tenant)).Should().HaveCount(3).And.OnlyContain(p => p.Estado == EstadoPropuestaRecordatorio.Descartada);
    }

    /// <summary>El choque también puede ser de la propuesta: el Gestor CAE la descarta mientras el proceso hace lo mismo.</summary>
    [Fact]
    public async Task Si_otra_persona_resuelve_antes_la_propuesta_los_demas_descartes_se_guardan()
    {
        await SembrarAsync(_tenant, EsperaTerminadaConPropuesta, EsperaTerminadaConPropuesta);
        var resueltaPorOtraPersona = Ahora.AddMinutes(-5);

        await PasarAsync(delante: new AntesDelPrimerGuardado(async conversacionId =>
        {
            await using var otro = CrearContexto(_tenant);
            (await otro.PropuestasRecordatorioConversacion.SingleAsync(p => p.ConversacionId == conversacionId))
                .Descartar(resueltaPorOtraPersona).EsExitoso.Should().BeTrue();
            await otro.SaveChangesAsync();
        }));

        (await PropuestasAsync(_tenant)).Should().OnlyContain(p => p.Estado == EstadoPropuestaRecordatorio.Descartada)
            .And.ContainSingle(p => p.ResueltaEnUtc == resueltaPorOtraPersona).And.ContainSingle(p => p.ResueltaEnUtc == Ahora);
        DebeHaberAplazado(1);
    }

    /// <summary>
    /// La Conversación salió de una espera y lleva días en otra. Si el descarte de la propuesta antigua se aplaza, la nueva
    /// espera con él: el índice único de PostgreSQL no admite dos Pendientes y su rechazo cortaría el resto del Tenant.
    /// </summary>
    [Fact]
    public async Task Con_el_descarte_aplazado_la_propuesta_de_la_espera_nueva_se_deja_para_el_pase_siguiente()
    {
        var conversacion = (await SembrarAsync(_tenant, EnOtraEsperaConLaPropuestaAntigua)).Single();

        await PasarAsync(delante: new AntesDelPrimerGuardado(id => CambiarAsync(id, OtroCliente)));

        var antigua = (await PropuestasAsync(_tenant)).Should().ContainSingle().Which;
        antigua.Estado.Should().Be(EstadoPropuestaRecordatorio.Pendiente);
        antigua.EsperaDesdeUtc.Should().NotBe(conversacion.EstadoDesdeUtc);

        await PasarAsync();

        (await PropuestasAsync(_tenant)).Should().HaveCount(2)
            .And.ContainSingle(p => p.Id == antigua.Id && p.Estado == EstadoPropuestaRecordatorio.Descartada)
            .And.ContainSingle(p => p.EsperaDesdeUtc == conversacion.EstadoDesdeUtc && p.Estado == EstadoPropuestaRecordatorio.Pendiente);
    }

    /// <summary>
    /// Más de dos lotes, con un choque en el primero: se tratan todos los demás una sola vez, el que choca no se reintenta en el
    /// mismo pase y el contexto no arrastra de un lote a otro lo que ya guardó, que es lo que encarecería cada guardado.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_mas_elementos_que_un_lote_los_trata_todos_sin_acumularlos_en_el_contexto(bool descarte)
    {
        const int lote = PropuestaRecordatoriosConversacionHostedService.ElementosPorLote;
        const int total = 2 * lote + 5;
        var sembradas = await SembrarAsync(_tenant, [.. Enumerable.Repeat<Func<Conversacion, PropuestaRecordatorioConversacion?>>(
            descarte ? EsperaTerminadaConPropuesta : EnEspera, total)]);
        Guid? cambiada = null;
        var rastreadas = new EntidadesRastreadasAlGuardar();

        await PasarAsync(delante: [rastreadas, new AntesDelPrimerGuardado(async conversacionId =>
        {
            cambiada = conversacionId;
            await CambiarAsync(conversacionId, OtroCliente);
        })]);

        cambiada.Should().NotBeNull("control: el cambio ocurre entre la lectura y el guardado");
        var tratada = descarte ? EstadoPropuestaRecordatorio.Descartada : EstadoPropuestaRecordatorio.Pendiente;
        (await PropuestasAsync(_tenant)).Where(p => p.Estado == tratada).Select(p => p.ConversacionId).Order()
            .Should().Equal(sembradas.Select(c => c.Id).Where(id => id != cambiada).Order());
        DebeHaberAplazado(1);
        rastreadas.PorGuardado.Should().HaveCount(total, "cada elemento se intenta guardar una sola vez")
            .And.OnlyContain(cuantas => cuantas <= 2 * lote, "como mucho están las Conversaciones y las propuestas de un lote");
    }

    /// <summary>Comparar la versión no la renueva: el proceso no puede hacer chocar a quien está escribiendo en la Conversación.</summary>
    [Fact]
    public async Task Sin_cambios_de_nadie_propone_y_descarta_sin_renovar_la_version_de_la_Conversacion()
    {
        var sembradas = await SembrarAsync(_tenant, EnEspera, EsperaTerminadaConPropuesta);

        await PasarAsync();

        (await PropuestasAsync(_tenant)).ToDictionary(p => p.ConversacionId, p => p.Estado).Should().BeEquivalentTo(
            new Dictionary<Guid, EstadoPropuestaRecordatorio>
            {
                [sembradas[0].Id] = EstadoPropuestaRecordatorio.Pendiente,
                [sembradas[1].Id] = EstadoPropuestaRecordatorio.Descartada
            });
        await using var lectura = CrearContexto(_tenant);
        foreach (var sembrada in sembradas)
            (await lectura.Conversaciones.SingleAsync(c => c.Id == sembrada.Id)).Version.Should().Be(sembrada.Version);
        DebeHaberAplazado(0);
    }

    [Fact]
    public async Task Tras_reiniciar_solo_se_recupera_una_reserva_antigua_sin_intento_y_en_la_misma_espera()
    {
        static PropuestaRecordatorioConversacion Reservar(Conversacion hilo, DateTime fecha)
        {
            EnEspera(hilo);
            var propuesta = PropuestaRecordatorioConversacion.ProponerSiCorresponde(
                hilo, Ahora.AddDays(-14), new CalendarioLaboralOperadorCae([]))!;
            propuesta.ReservarParaGraph(fecha).EsExitoso.Should().BeTrue();
            return propuesta;
        }

        var hilos = await SembrarAsync(_tenant,
            hilo => Reservar(hilo, Ahora.AddHours(-2)),
            hilo => Reservar(hilo, Ahora),
            hilo =>
            {
                var iniciada = Reservar(hilo, Ahora.AddHours(-2));
                iniciada.IniciarEnvioReservado().EsExitoso.Should().BeTrue();
                return iniciada;
            },
            hilo =>
            {
                var antigua = Reservar(hilo, Ahora.AddHours(-2));
                hilo.CambiarEstado(EstadoConversacion.Abierta, Ahora.AddHours(-1)).EsExitoso.Should().BeTrue();
                return antigua;
            });
        var anteriores = (await PropuestasAsync(_tenant)).ToDictionary(p => p.ConversacionId);

        await PasarAsync();
        await PasarAsync();

        var actuales = (await PropuestasAsync(_tenant)).ToDictionary(p => p.ConversacionId);
        actuales.Values.Select(p => p.Id).Should().BeEquivalentTo(anteriores.Values.Select(p => p.Id));
        actuales[hilos[0].Id].Estado.Should().Be(EstadoPropuestaRecordatorio.Pendiente);
        actuales[hilos[0].Id].ResueltaEnUtc.Should().BeNull();
        actuales[hilos[1].Id].Estado.Should().Be(EstadoPropuestaRecordatorio.Reservada);
        actuales[hilos[2].Id].Estado.Should().Be(EstadoPropuestaRecordatorio.Aprobada);
        actuales[hilos[3].Id].Estado.Should().Be(EstadoPropuestaRecordatorio.Descartada);
    }

    private static PropuestaRecordatorioConversacion? EnEspera(Conversacion conversacion)
    {
        conversacion.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, Ahora.AddDays(-20)).EsExitoso.Should().BeTrue();
        return null;
    }

    private static PropuestaRecordatorioConversacion? EsperaTerminadaConPropuesta(Conversacion conversacion)
    {
        EnEspera(conversacion);
        // Seis días después de empezar la espera: dos laborables con un fin de semana en medio ocupan hasta cinco, así que el
        // plazo ha vencido sea cual sea el día y la hora en que corra la prueba.
        var propuesta = PropuestaRecordatorioConversacion.ProponerSiCorresponde(
            conversacion, Ahora.AddDays(-14), new CalendarioLaboralOperadorCae([]));
        propuesta.Should().NotBeNull();
        conversacion.CambiarEstado(EstadoConversacion.Abierta, Ahora.AddDays(-13)).EsExitoso.Should().BeTrue();
        return propuesta;
    }

    private static PropuestaRecordatorioConversacion? EnOtraEsperaConLaPropuestaAntigua(Conversacion conversacion)
    {
        var propuesta = EsperaTerminadaConPropuesta(conversacion);
        conversacion.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, Ahora.AddDays(-10)).EsExitoso.Should().BeTrue();
        return propuesta;
    }

    /// <summary>Una Conversación de correo por preparación, cada una con su Cliente empresarial, que la identifica al pedir el calendario.</summary>
    private async Task<List<Conversacion>> SembrarAsync(
        Guid tenantId, params Func<Conversacion, PropuestaRecordatorioConversacion?>[] preparaciones)
    {
        await using var siembra = CrearContexto(tenantId);
        var sembradas = new List<Conversacion>();
        foreach (var preparar in preparaciones)
        {
            var conversacion = new Conversacion("Documentación pendiente", Guid.NewGuid());
            if (preparar(conversacion) is { } propuesta)
                siembra.Add(propuesta);
            siembra.Add(conversacion);
            sembradas.Add(conversacion);
        }

        await siembra.SaveChangesAsync();
        return sembradas;
    }

    private async Task CambiarAsync(Guid conversacionId, string cambio)
    {
        await using var otro = CrearContexto(_tenant);
        var conversacion = await otro.Conversaciones.SingleAsync(c => c.Id == conversacionId);
        switch (cambio)
        {
            case OtroMensaje:
                conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@ejemplo.es",
                    "<p>Ya lo tenéis.</p>", conversacion.FechaUltimoMensajeUtc.AddMinutes(1));
                break;
            case OtroEstado:
                conversacion.CambiarEstado(EstadoConversacion.Resuelta).EsExitoso.Should().BeTrue();
                break;
            case OtroCliente:
                conversacion.AsignarCliente(Guid.NewGuid());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(cambio), cambio, null);
        }

        await otro.SaveChangesAsync();
    }

    private async Task<List<PropuestaRecordatorioConversacion>> PropuestasAsync(Guid tenantId)
    {
        await using var lectura = CrearContexto(tenantId);
        return await lectura.PropuestasRecordatorioConversacion.AsNoTracking().ToListAsync();
    }

    /// <summary>Un choque se cuenta en el resumen del Tenant; no es un error.</summary>
    private void DebeHaberAplazado(int cuantas)
    {
        _registro.Entradas.Should().NotContain(e => e.Nivel >= LogLevel.Warning);
        _registro.Entradas.Where(e => e.Contenido.Contains($"TenantId={_tenant}", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Contenido.Should().Contain($"Aplazadas={cuantas} ");
    }

    private async Task PasarAsync(IContextoOperativoConversacionService? calendario = null, params IInterceptor[] delante)
    {
        // El servicio solo usa el Id de cada Tenant; el de la prueba va primero, para que el otro se procese después del choque.
        var tenants = new TenantsQueryContextFalso();
        tenants.ListaTenants.AddRange([ConId(_tenant), ConId(_otroTenant)]);

        var servicios = new ServiceCollection();
        servicios.AddSingleton<ITenantsQueryContext>(tenants);
        servicios.AddScoped(_ => CrearContexto(new TenantActualAmbiental { TenantId = AmbitoTenantExplicito.TenantIdActual }, delante, []));
        servicios.AddScoped<IConversacionRepository, ConversacionRepository>();
        servicios.AddSingleton(calendario ?? new CalendarioConAviso(_ => Task.CompletedTask));
        servicios.AddSingleton(Options.Create(new CalendariosOperadorCaeOptions()));
        servicios.AddScoped<PlazosConversacionService>();
        await using var proveedor = servicios.BuildServiceProvider();

        using var servicio = new PropuestaRecordatoriosConversacionHostedService(
            proveedor.GetRequiredService<IServiceScopeFactory>(), new SinLider(), _registro);
        await servicio.ProcesarAsync(Ahora, CancellationToken.None);
    }

    private static Tenant ConId(Guid id)
    {
        var tenant = new Tenant("Tenant propietario de prueba");
        typeof(Tenant).GetProperty(nameof(Tenant.Id))!.SetValue(tenant, id);
        return tenant;
    }

    /// <summary>Sin Operador CAE resuelto se usa el calendario por defecto; consultarlo es lo que da tiempo al cambio ajeno.</summary>
    private sealed class CalendarioConAviso(Func<Guid?, Task> aviso) : IContextoOperativoConversacionService
    {
        public async Task<OperacionDeConversacion?> ResolverAsync(
            Guid propietarioTenantId, Guid? clienteEmpresarialId, Guid? empresaId, CancellationToken cancellationToken)
        {
            await aviso(clienteEmpresarialId);
            return null;
        }

        public Task AvisarCriticaAsync(OperacionDeConversacion operacion, Guid eventoId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("El proceso de recordatorios no avisa de conversaciones Críticas.");
    }

    /// <summary>Algo que pasa con el primer guardado ya en marcha, con la Conversación de la propuesta que se va a escribir.</summary>
    private sealed class AntesDelPrimerGuardado(Func<Guid, Task> aviso) : SaveChangesInterceptor
    {
        private bool _avisado;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_avisado)
                return result;
            _avisado = true;
            await aviso(eventData.Context!.ChangeTracker.Entries<PropuestaRecordatorioConversacion>()
                .First(e => e.State is EntityState.Added or EntityState.Modified).Entity.ConversacionId);
            return result;
        }
    }

    /// <summary>Cuántas entidades tiene el contexto al empezar cada guardado: es lo que recorren los interceptores.</summary>
    private sealed class EntidadesRastreadasAlGuardar : SaveChangesInterceptor
    {
        public List<int> PorGuardado { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            PorGuardado.Add(eventData.Context!.ChangeTracker.Entries().Count());
            return ValueTask.FromResult(result);
        }
    }

    private sealed class SinLider : IEleccionLiderService
    {
        public Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken) =>
            throw new NotSupportedException("La prueba llama al ciclo directamente.");
    }
}
