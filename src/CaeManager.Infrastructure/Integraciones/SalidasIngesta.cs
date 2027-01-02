using System.Text.Json;
using System.Text.Json.Serialization;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Configuracion;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.Integraciones;

internal enum EfectoIngesta { Aviso = 1, Triaje = 2, Acuse = 3 }

/// <summary>Una intención por efecto y por Id interno del entrante, sin datos de contacto ni contenido.</summary>
internal sealed record SalidaIngesta(Guid ConexionId, Guid ConversacionId, Guid MensajeId, EfectoIngesta Efecto) : IEventoDominio
{
    public const string TipoEstable = "Comunicaciones.SalidaIngesta";
    [JsonIgnore] public string Tipo => TipoEstable;
    [JsonIgnore] public short VersionEsquema => 1;
    [JsonIgnore] public Guid AgregadoId => ConversacionId;
    [JsonIgnore] public string ClaveIdempotencia => $"{MensajeId:D}/{(int)Efecto}";
}

/// <summary>
/// La intención se inserta en el contexto de la ingesta. Solo se entrega si se ve desde otro contexto, incluso cuando
/// el COMMIT no respondió. Un rollback, una reentrega o un ganador distinto del mismo wamid no acreditan esta intención.
/// Si la base sigue inaccesible, el despachador la encontrará cuando vuelva.
/// </summary>
internal sealed class SalidasIngesta(
    IServiceProvider servicios, IServiceScopeFactory ambitos, Guid tenantId, Guid conexionId, ILogger logger) : ISalidasWhatsApp
{
    private readonly List<SalidaIngesta> _salidas = [];

    public void RegistrarAviso(Guid mensajeId, Guid conversacionId) =>
        Registrar(new(conexionId, conversacionId, mensajeId, EfectoIngesta.Aviso));

    public IIntentoSalidaIngesta RegistrarTriaje(Guid mensajeId, Guid conversacionId)
    {
        var salida = new SalidaIngesta(conexionId, conversacionId, mensajeId, EfectoIngesta.Triaje);
        Registrar(salida);
        return IntentoInmediato(salida);
    }

    public void RegistrarAcuse(AcusePendiente acuse) =>
        Registrar(new(conexionId, acuse.ConversacionId, acuse.MensajeId, EfectoIngesta.Acuse));

    private void Registrar(SalidaIngesta salida)
    {
        new RegistroDeEventos(servicios.GetRequiredService<CaeManagerDbContext>(), TimeProvider.System).Registrar(salida);
        _salidas.Add(salida);
    }

    public IIntentoSalidaIngesta IntentoDeAcuse(Guid mensajeId) =>
        IntentoInmediato(_salidas.Single(s => s.MensajeId == mensajeId && s.Efecto == EfectoIngesta.Acuse));

    private IntentoSalida IntentoInmediato(SalidaIngesta salida) => new(ambitos, tenantId, async () =>
    {
        var id = await ConfirmadaAsync(salida);
        if (id.HasValue)
            _salidas.Remove(salida);
        return id;
    });

    private async Task<Guid?> ConfirmadaAsync(SalidaIngesta salida)
    {
        using var ambito = ambitos.CreateScope();
        var bd = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        if (bd.TenantPropietarioId != tenantId)
            throw new InvalidOperationException("La lectura requiere el Tenant propietario de la ingesta.");
        return await bd.EventosDeTipo(salida.Tipo)
            .Where(e => e.TenantId == tenantId && e.AgregadoId == salida.ConversacionId && e.ClaveIdempotencia == salida.ClaveIdempotencia)
            .Select(e => (Guid?)e.Id).SingleOrDefaultAsync();
    }

    public async Task EntregarConfirmadasAsync()
    {
        foreach (var salida in _salidas)
        {
            try
            {
                if (await ConfirmadaAsync(salida) is { } id)
                    await EntregarAsync(ambitos, tenantId, id, salida);
            }
            catch (Exception ex)
            {
                logger.LogWarning("No se pudo completar {Efecto} del mensaje {MensajeId} ({TipoExcepcion}).",
                    salida.Efecto, salida.MensajeId, ex.GetType().Name);
            }
        }
    }

    // Esta marca es distinta de la de fin del despacho. Se confirma ANTES de salir del proceso y fuera de la
    // transacción reintentable del despachador. Si se pierde su propio COMMIT solo vale el Id de este intento.
    internal const string Intento = "Comunicaciones.IntentoSalidaIngesta";
    internal const string Fin = "Comunicaciones.FinSalidaIngesta";

    internal sealed class IntentoSalida(
        IServiceScopeFactory ambitos, Guid tenantId, Func<Task<Guid?>> confirmar) : IIntentoSalidaIngesta
    {
        private Guid? _propio;

        public async Task<bool> ReservarAsync()
        {
            if (await confirmar() is not { } id || !await MarcarAsync(ambitos, tenantId, id, Intento))
                return false;
            _propio = id;
            return true;
        }

        public async Task FinalizarAsync()
        {
            if (_propio is not { } id)
                throw new InvalidOperationException("Solo quien reservó la salida puede finalizarla.");
            await MarcarAsync(ambitos, tenantId, id, Fin);
        }
    }

    private static async Task<bool> MarcarAsync(IServiceScopeFactory ambitos, Guid tenantId, Guid eventoId, string nombre)
    {
        using var ambito = ambitos.CreateScope();
        var bd = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        if (bd.TenantPropietarioId != tenantId)
            throw new InvalidOperationException("La reserva requiere el Tenant propietario de la ingesta.");

        var marca = MarcaDeProcesamiento.Registrar(eventoId, nombre, DateTime.UtcNow);
        bd.Add(marca);
        try
        {
            await bd.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch
        {
            using var lectura = ambitos.CreateScope();
            var actual = lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            if (actual.TenantPropietarioId != tenantId) throw;
            var ganador = await actual.Set<MarcaDeProcesamiento>()
                .Where(m => m.TenantId == tenantId && m.EventoId == eventoId && m.Suscriptor == nombre)
                .Select(m => (Guid?)m.Id).SingleOrDefaultAsync();
            if (ganador is null) throw;
            return ganador == marca.Id;
        }
    }

    internal static async Task EntregarAsync(IServiceScopeFactory ambitos, Guid tenantId, Guid eventoId, SalidaIngesta salida)
    {
        using var ambito = ambitos.CreateScope();
        var servicios = ambito.ServiceProvider;
        var bd = servicios.GetRequiredService<CaeManagerDbContext>();
        if (bd.TenantPropietarioId != tenantId)
            throw new InvalidOperationException("La entrega requiere el Tenant propietario de la ingesta.");
        // Vincula también el payload a la fila visible. La coordenada ambiental por sí sola no acredita el evento.
        var payload = await bd.EventosDeTipo(salida.Tipo)
            .Where(e => e.TenantId == tenantId && e.Id == eventoId && e.AgregadoId == salida.ConversacionId
                && e.VersionEsquema == salida.VersionEsquema && e.ClaveIdempotencia == salida.ClaveIdempotencia)
            .Select(e => e.Payload).SingleOrDefaultAsync();
        if (payload is null || JsonSerializer.Deserialize<SalidaIngesta>(payload) != salida)
            throw new InvalidOperationException("La intención no coincide con la salida del Tenant propietario.");

        if (await FinalizadaAsync())
            return;
        var intento = new IntentoSalida(ambitos, tenantId, () => Task.FromResult<Guid?>(eventoId));
        switch (salida.Efecto)
        {
            case EfectoIngesta.Aviso:
                await IngestaWebhookWhatsAppHostedService.PublicarAvisoAsync(servicios, tenantId, salida.ConversacionId, intento);
                break;
            case EfectoIngesta.Triaje:
                await servicios.GetRequiredService<IngestaWebhookWhatsAppService>()
                    .RecuperarTriajeAsync(salida.ConexionId, salida.ConversacionId, salida.MensajeId, intento);
                break;
            case EfectoIngesta.Acuse:
                var acuse = await servicios.GetRequiredService<IngestaWebhookService>()
                    .RecuperarAcuseAsync(salida.ConexionId, salida.ConversacionId, salida.MensajeId);
                if (acuse is null || !acuse.Conexion.OperativaVerificada(DateTime.UtcNow)) return;
                await servicios.GetRequiredService<AcuseAutomaticoBuzonService>().RecuperarAsync(acuse, intento);
                break;
            default:
                throw new InvalidOperationException("Efecto de ingesta desconocido.");
        }
        await FinalizadaAsync();

        // Si hay otra entrega en curso se volverá a leer su resultado. Una reserva huérfana acabará
        // en Fallido para conciliación, nunca en Despachado ni en un segundo intento externo.
        async Task<bool> FinalizadaAsync()
        {
            var marcas = await bd.Set<MarcaDeProcesamiento>()
                .Where(m => m.TenantId == tenantId && m.EventoId == eventoId && (m.Suscriptor == Intento || m.Suscriptor == Fin))
                .Select(m => m.Suscriptor).ToListAsync();
            if (marcas.Contains(Fin)) return true;
            if (marcas.Contains(Intento)) throw new ResultadoSalidaInciertoException();
            return false;
        }
    }
}

internal sealed class ResultadoSalidaInciertoException()
    : Exception("La salida de ingesta tiene una reserva sin resultado. Requiere conciliación si persiste.");

internal sealed class SuscriptorSalidasIngesta(
    IServiceScopeFactory ambitos, CaeManagerDbContext bd, IOptions<Microsoft365GraphOptions> correo,
    IOptions<WhatsAppCloudApiOptions> whatsApp) : ISuscriptorDeEventos
{
    public string Nombre => "Comunicaciones.RecuperarSalidaIngesta";
    public bool Atiende(string tipo) => tipo == SalidaIngesta.TipoEstable;

    public async Task<DateTime> ProcesarAsync(EventoLeido evento, CancellationToken cancellationToken)
    {
        if (!Atiende(evento.Tipo) || evento.VersionEsquema != 1 || bd.TenantPropietarioId is not { } tenantId
            || JsonSerializer.Deserialize<SalidaIngesta>(evento.Payload) is not { } salida
            || salida.ConversacionId != evento.AgregadoId)
            throw new InvalidOperationException("La salida de ingesta no es válida.");

        // El despachador general también recorre Tenants inactivos. Se aplican las puertas del consumidor de origen.
        using var ambito = ambitos.CreateScope();
        var servicios = ambito.ServiceProvider;
        var esCorreo = salida.Efecto == EfectoIngesta.Acuse;
        var tarea = esCorreo ? CatalogoAutomatizaciones.IngestaCorreoM365 : CatalogoAutomatizaciones.IngestaWhatsApp;
        if (!(esCorreo ? correo.Value.EstaConfigurado : whatsApp.Value.EstaConfigurado)
            || !await servicios.GetRequiredService<ITenantsQueryContext>().Tenants
                .AnyAsync(t => t.Id == tenantId && t.Estado == EstadoTenant.Activo, cancellationToken)
            || !await servicios.GetRequiredService<IRegistroAutomatizacionesService>().EstaActivoAsync(tarea, cancellationToken))
            throw new InvalidOperationException("El canal de ingesta no está activo para el Tenant propietario.");

        await SalidasIngesta.EntregarAsync(ambitos, tenantId, evento.Id, salida);
        return DateTime.UtcNow;
    }
}
