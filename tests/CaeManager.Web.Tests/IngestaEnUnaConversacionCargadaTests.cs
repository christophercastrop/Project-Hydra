using System.Reflection;
using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Un mensaje que llega por correo o por WhatsApp a una conversación que otra persona tiene cargada. Con el
/// <see cref="CaeManagerDbContext"/> real: la versión la compara y la renueva el guardado, no la ingesta.
/// </summary>
public class IngestaEnUnaConversacionCargadaTests : HiloReasignadoEnOtroCircuito
{
    private const string Telefono = "+34600000000";
    private const string ExternoNuevo = "externo-nuevo";
    private static readonly TimeSpan UmbralEstancado = TimeSpan.FromMinutes(15);

    private readonly DateTime _fechaDelUltimo = DateTime.UtcNow.AddMinutes(-5);
    private readonly IMicrosoft365GraphClient _graph = DispatchProxy.Create<IMicrosoft365GraphClient, ProveedorQueEntrega>();
    private readonly IWhatsAppCloudApiClient _meta = DispatchProxy.Create<IWhatsAppCloudApiClient, ProveedorQueEntrega>();
    private Guid _hiloId;
    private Guid _conexionDelHiloId;

    /// <summary>
    /// Con la fecha anterior o igual, la del último mensaje de la conversación no cambia: solo la versión puede avisar a quien la
    /// tenía cargada.
    /// </summary>
    [Theory]
    [InlineData(CanalConversacion.Correo, -60)]
    [InlineData(CanalConversacion.Correo, 0)]
    [InlineData(CanalConversacion.WhatsApp, -60)]
    [InlineData(CanalConversacion.WhatsApp, 0)]
    public async Task Un_segundo_mensaje_que_no_adelanta_la_fecha_hace_chocar_a_quien_tenia_cargada_la_conversacion(
        CanalConversacion canal, int minutosDesdeElUltimo)
    {
        var eventoId = await SembrarAsync(canal, _fechaDelUltimo.AddMinutes(minutosDesdeElUltimo));
        await using var otraPersona = CrearContexto(_tenant);
        var cargada = await otraPersona.Conversaciones.SingleAsync(c => c.Id == _hiloId);

        await IngerirAsync(canal, eventoId);

        await using var lectura = CrearContexto(_tenant);
        (await EntrantesNuevosAsync(lectura)).Should().Be(1);
        var guardada = await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        guardada.FechaUltimoMensajeUtc.Should().Be(cargada.FechaUltimoMensajeUtc, "control del instrumento: la fecha no la delata");
        guardada.Version.Should().NotBe(cargada.Version);
        cargada.Asignar(Guid.NewGuid());
        var guardar = () => otraPersona.SaveChangesAsync();
        await guardar.Should().ThrowAsync<DbUpdateConcurrencyException>("se decidió sin conocer el mensaje que ahora consta");
    }

    /// <summary>
    /// Otra persona guarda la conversación mientras se ingiere el mensaje. El guardado choca entero, así que el evento sigue en
    /// proceso; al recuperarlo y procesarlo otra vez el mensaje consta, y una segunda entrega del proveedor no lo repite.
    /// </summary>
    [Theory]
    [InlineData(CanalConversacion.Correo)]
    [InlineData(CanalConversacion.WhatsApp)]
    public async Task Un_choque_al_guardar_lo_ingerido_ni_pierde_ni_duplica_el_mensaje(CanalConversacion canal)
    {
        var eventoId = await SembrarAsync(canal, _fechaDelUltimo.AddMinutes(1));
        var ejecutivo = Guid.NewGuid();
        var ingerir = () => IngerirAsync(canal, eventoId, async () =>
        {
            await using var otro = CrearContexto(_tenant);
            (await otro.Conversaciones.SingleAsync(c => c.Id == _hiloId)).Asignar(ejecutivo);
            await otro.SaveChangesAsync();
        });

        await ingerir.Should().ThrowAsync<DbUpdateConcurrencyException>();

        await using (var trasElChoque = CrearContexto(_tenant))
        {
            (await EntrantesNuevosAsync(trasElChoque)).Should().Be(0, "el mensaje y su evento se guardan juntos o no se guardan");
            var evento = await trasElChoque.EventosWebhook.SingleAsync(e => e.Id == eventoId);
            evento.Estado.Should().Be(EstadoEventoWebhook.Procesando, "no se da por resuelto");
            evento.RecuperarSiEstancado(UmbralEstancado, DateTime.UtcNow.Add(UmbralEstancado).AddMinutes(1));
            evento.Estado.Should().Be(EstadoEventoWebhook.Pendiente);
            evento.MarcarEnProceso();
            await trasElChoque.SaveChangesAsync();
        }

        await IngerirAsync(canal, eventoId);
        await IngerirAsync(canal, await RecibirEventoAsync());

        await using var lectura = CrearContexto(_tenant);
        (await EntrantesNuevosAsync(lectura)).Should().Be(1);
        (await lectura.EventosWebhook.ToListAsync()).Should().HaveCount(2)
            .And.OnlyContain(e => e.Estado == EstadoEventoWebhook.Completado);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).EjecutivoAsignadoId
            .Should().Be(ejecutivo, "la ingesta no pisa lo que guardó la otra persona");
    }

    private Task<int> EntrantesNuevosAsync(CaeManagerDbContext contexto) =>
        contexto.Mensajes.CountAsync(m => m.ConversacionId == _hiloId && m.MensajeExternoId == ExternoNuevo);

    /// <summary>Como el servicio en segundo plano: el evento reclamado se procesa y se guarda con lo ingerido, en un contexto por evento.</summary>
    private async Task IngerirAsync(CanalConversacion canal, Guid eventoId, Func<Task>? alGuardar = null)
    {
        await using var contexto = CrearContexto(
            new TenantActualAmbiental { TenantId = _tenant }, alGuardar is null ? [] : [new AlGuardar(alGuardar)], []);
        var evento = await contexto.EventosWebhook.SingleAsync(e => e.Id == eventoId);
        if (canal == CanalConversacion.Correo)
            await IngestaDeCorreo(contexto, _graph, Doble.De<IFileStorageService>()).ProcesarAsync(evento, CancellationToken.None);
        else
            await IngestaDeWhatsApp(contexto, _meta, Doble.De<IFileStorageService>()).ProcesarAsync(evento, CancellationToken.None);
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado, "control del instrumento: la ingesta no falla antes de guardar");
        await contexto.SaveChangesAsync();
    }

    // La conversación no tiene Cliente empresarial: lo que solo se hace con él (sugerencias, relevancia) no se llama.
    internal static IngestaWebhookService IngestaDeCorreo(
        CaeManagerDbContext contexto, IMicrosoft365GraphClient graph, IFileStorageService almacenamiento,
        ILogger<IngestaWebhookService>? registro = null) => new(
        new ConexionIntegracionRepository(contexto), new ConversacionRepository(contexto), graph,
        new AccesoGraphService(new CredencialIntegracionRepository(contexto), graph), almacenamiento,
        Doble.De<ISugerenciaVisitaCorreoService>(), Doble.De<ISugerenciaGestionCorreoService>(),
        Doble.De<IResolucionParticipanteConversacionService>(),
        Doble.De<IResolucionProveedorPlataformaCaeService>((IReadOnlyList<ProveedorPlataformaCaeCandidatoDto>)[]),
        new ClasificacionRuidoMensajeRepository(contexto), Doble.De<IClasificacionRuidoMensajeService>(), Doble.De<IRelevanciaCaeService>(),
        SinEfecto.De<IAlertaCriticaService>(), registro ?? NullLogger<IngestaWebhookService>.Instance, SinEfecto.De<IIntencionConversacionService>(),
        elegibilidadResponsable: null!);

    internal static IngestaWebhookWhatsAppService IngestaDeWhatsApp(
        CaeManagerDbContext contexto, IWhatsAppCloudApiClient meta, IFileStorageService almacenamiento,
        ILogger<IngestaWebhookWhatsAppService>? registro = null, IAlertaCriticaService? alertaCritica = null,
        ITransaccionDeComando? transaccion = null, IBloqueoAccesoEfectivo? bloqueo = null) => new(
        new ConexionIntegracionRepository(contexto), new LineaWhatsAppRepository(contexto), new ConversacionRepository(contexto),
        new ContactoWhatsAppRepository(contexto), Doble.De<IEmpresaRepository>(), meta, almacenamiento, contexto,
        alertaCritica ?? SinEfecto.De<IAlertaCriticaService>(), registro ?? NullLogger<IngestaWebhookWhatsAppService>.Instance,
        SinEfecto.De<IIntencionConversacionService>(), contexto, new EventoWebhookRepository(contexto), TodosPuedenAtender(),
        new ElegibilidadRetenida(
            Administradores(), bloqueo ?? new EscriturasTrasReasignarElHiloEnOtroCircuitoTests.SinRetenerElAcceso(), TodosPuedenAtender()),
        transaccion ?? new TransaccionDeComando(contexto));

    // Una cuenta activa con el rol Administrador no llega a preguntar por carteras ni por Empresas.
    private static ResponsableBuzonElegible TodosPuedenAtender() => new(
        Administradores(), null!, null!, null!, null!, null!);

    private static IDirectorioDestinosCartera Administradores() =>
        Doble.De<IDirectorioDestinosCartera>(new DestinoCartera(true, "Administrador", null, false));

    /// <summary>Una conversación con un mensaje y el evento, ya reclamado, que trae el segundo.</summary>
    private async Task<Guid> SembrarAsync(CanalConversacion canal, DateTime fechaDelSegundo)
    {
        ((ProveedorQueEntrega)(object)_graph).FechaUtc = ((ProveedorQueEntrega)(object)_meta).FechaUtc = fechaDelSegundo;
        await using (var siembra = CrearContexto(_tenant))
        {
            Conversacion hilo;
            if (canal == CanalConversacion.Correo)
            {
                var buzon = new ConexionIntegracion("cae@ejemplo.es", "Buzón CAE");
                buzon.FijarIdentidadBuzon("identidad-cae");
                buzon.MarcarIdentidadVerificada(DateTime.UtcNow);
                hilo = new Conversacion("Documentación");
                hilo.AsociarConexion(buzon.Id, "hilo-1");
                _conexionDelHiloId = buzon.Id;
                siembra.AddRange(buzon, new CredencialIntegracion(buzon.Id, "refresco-inicial"));
            }
            else
            {
                var linea = new ConexionIntegracion("+34600000001", "Línea", proveedor: ProveedorIntegracion.WhatsApp);
                hilo = Conversacion.CrearWhatsApp(Telefono, linea.Id, null, null);
                _conexionDelHiloId = linea.Id;
                siembra.AddRange(linea, new LineaWhatsApp(
                    linea.Id, "111222333", "waba-1", "+34600000001", "token", ModoAsignacionLinea.GestorFijo, Guid.NewGuid()));
            }

            hilo.AgregarMensaje(DireccionMensaje.Entrante, canal, "contacto@ejemplo.es", "Hola", _fechaDelUltimo, "externo-primero");
            hilo.AlinearFechaConLosMensajes();
            _hiloId = hilo.Id;
            siembra.Add(hilo);
            await siembra.SaveChangesAsync();
        }

        return await RecibirEventoAsync();
    }

    private async Task<Guid> RecibirEventoAsync()
    {
        await using var contexto = CrearContexto(_tenant);
        var evento = new EventoWebhook(_conexionDelHiloId, "{}");
        evento.MarcarEnProceso();
        contexto.Add(evento);
        await contexto.SaveChangesAsync();
        return evento.Id;
    }

    /// <summary>Microsoft 365 o Meta entregando siempre el mismo segundo mensaje del hilo.</summary>
    public class ProveedorQueEntrega : EnviosConCambiosPendientesTests.Proveedor
    {
        public DateTime FechaUtc { get; set; }

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos) => metodo!.Name switch
        {
            nameof(IMicrosoft365GraphClient.ExtraerMensajeIdsDeNotificacion) => (IReadOnlyList<string>)[ExternoNuevo],
            nameof(IMicrosoft365GraphClient.ObtenerMensajeAsync) => Task.FromResult(CaeManager.Domain.Common.Result.Exito(new MensajeGraphDto(
                ExternoNuevo, "hilo-1", "Documentación", "contacto@ejemplo.es", "Gracias", FechaUtc, [], []))),
            nameof(IWhatsAppCloudApiClient.ExtraerNotificacion) => new NotificacionWhatsAppDto(
                "111222333", [new(ExternoNuevo, Telefono, "Contacto", "text", "Gracias", null, null, null, FechaUtc)], []),
            _ => base.Invoke(metodo, argumentos)
        };
    }

    /// <summary>Un servicio que termina sin hacer nada.</summary>
    public class SinEfecto : DispatchProxy
    {
        public static T De<T>() where T : class => Create<T, SinEfecto>();

        protected override object? Invoke(MethodInfo? metodo, object?[]? argumentos) =>
            metodo!.ReturnType == typeof(Task) ? Task.CompletedTask : throw new NotSupportedException($"El doble no responde a {metodo.Name}.");
    }
}