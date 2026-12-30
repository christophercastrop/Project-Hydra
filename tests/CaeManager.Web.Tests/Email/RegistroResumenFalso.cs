using CaeManager.Infrastructure.Alertas;

namespace CaeManager.Web.Tests.Email;

internal sealed class RegistroResumenFalso : IRegistroResumen
{
    private readonly Dictionary<(Guid, DateOnly, string), bool> _filas = [];
    public Action? AlReservar { get; set; }
    public Action? AlFinalizar { get; set; }

    public Task<EstadoReserva> ReservarAsync(Guid tenant, DateOnly dia, string huella, CancellationToken ct)
    {
        var clave = (tenant, dia, huella);
        AlReservar?.Invoke();
        return Task.FromResult(_filas.TryAdd(clave, false) ? EstadoReserva.Nueva :
            _filas[clave] ? EstadoReserva.Confirmada : EstadoReserva.Incierta);
    }

    public Task FinalizarAsync(Guid tenant, DateOnly dia, string huella, bool aceptado, CancellationToken ct)
    {
        if (aceptado) _filas[(tenant, dia, huella)] = true;
        else _filas.Remove((tenant, dia, huella));
        AlFinalizar?.Invoke();
        return Task.CompletedTask;
    }
}
