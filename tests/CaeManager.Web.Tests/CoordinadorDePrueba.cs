using CaeManager.Application.Common;
using CaeManager.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.Web.Tests;

/// <summary>Lector de huella que devuelve lo que fije el caso: el alcance, un fallo o una espera.</summary>
internal sealed class LectorDeHuellaDePrueba : ILectorHuellaDeAlcance
{
    public static readonly HuellaDeAlcance Entera = new(
        Autorizada: true, Usuario: null, TenantDeOrigen: null, Rol: null, Tenant: null, Operacion: null, SesionPrivilegiada: null, PapelActivo.Outbound, OutboundCerrado: false,
        SinRecorte: true, TenantEntero: true, new HashSet<Guid>());

    public HuellaDeAlcance Huella { get; set; } = Entera;
    public Exception? Fallo { get; set; }
    public Func<Task>? AntesDeResponder { get; set; }
    public List<bool> Lecturas { get; } = [];

    public async Task<HuellaDeAlcance> LeerAsync(bool descartarMemoria)
    {
        lock (Lecturas) Lecturas.Add(descartarMemoria);
        // El alcance se lee al empezar: un cambio durante la espera no lo ve esta lectura.
        var (huella, fallo) = (Huella, Fallo);
        if (AntesDeResponder is { } esperar) await esperar();
        return fallo is null ? huella : throw fallo;
    }
}

/// <summary>El coordinador del circuito con la huella inicial ya guardada, como al abrirse el circuito.</summary>
internal static class CoordinadorDePrueba
{
    public static (CoordinadorDeRelectura Coordinador, LectorDeHuellaDePrueba Lector) Crear(
        ITenantActual? tenantActual = null, HuellaDeAlcance? inicial = null, PuertaAccesoDatos? puerta = null,
        TimeProvider? reloj = null)
    {
        var lector = new LectorDeHuellaDePrueba();
        if (inicial is not null) lector.Huella = inicial;
        var coordinador = new CoordinadorDeRelectura(
            lector, puerta ?? new PuertaAccesoDatos(), tenantActual ?? new SinTenant(), NullLogger<CoordinadorDeRelectura>.Instance,
            reloj);
        coordinador.GuardarHuellaInicialAsync().GetAwaiter().GetResult();
        return (coordinador, lector);
    }

    /// <summary>Lo registra en el ámbito. TryAdd: un caso que necesita el suyo lo pone antes.</summary>
    public static LectorDeHuellaDePrueba Registrar(IServiceCollection servicios, ITenantActual? tenantActual = null)
    {
        var (coordinador, lector) = Crear(tenantActual);
        servicios.TryAddScoped(_ => coordinador);
        return lector;
    }

    private sealed class SinTenant : ITenantActual
    {
        public Guid? TenantId => null;
    }
}
