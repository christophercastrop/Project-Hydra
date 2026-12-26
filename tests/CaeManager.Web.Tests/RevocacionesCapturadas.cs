using CaeManager.Infrastructure.Identity;

namespace CaeManager.Web.Tests;

/// <summary>
/// Registro de sesiones que solo anota las revocaciones de «las demás sesiones», para las páginas que
/// activan el segundo factor (decisión de 2026-11-11: activarlo revoca las demás sesiones de la cuenta).
/// </summary>
internal sealed class RevocacionesCapturadas : IRegistroSesionesUsuario
{
    /// <summary>Solo esa llamada a <see cref="CerrarLasDemasAsync"/>, contando desde 1.</summary>
    public int? LanzaEnNumero { get; set; }

    /// <summary>Para mirar en qué estado está lo demás en el instante de revocar.</summary>
    public Action? AlCerrarLasDemas { get; set; }

    public List<(Guid UsuarioId, Guid? SidConservada)> DemasCerradas { get; } = [];

    public Task<int> CerrarLasDemasAsync(Guid usuarioId, Guid? sidConservada, CancellationToken ct = default)
    {
        DemasCerradas.Add((usuarioId, sidConservada));
        AlCerrarLasDemas?.Invoke();
        return LanzaEnNumero == DemasCerradas.Count
            ? throw new InvalidOperationException("fallo simulado")
            : Task.FromResult(1);
    }

    public Task<int> CerrarTodasAsync(Guid usuarioId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> EstaVigenteAsync(Guid usuarioId, Guid sid, CancellationToken ct = default) => Task.FromResult(true);
    public Task RegistrarAsync(Guid usuarioId, Guid tenantPropietarioId, Guid sid, CancellationToken ct = default) => throw new NotSupportedException();

    public List<(Guid UsuarioId, Guid Sid)> Revocadas { get; } = [];

    public Task<bool> RevocarAsync(Guid usuarioId, Guid sid, CancellationToken ct = default)
    {
        Revocadas.Add((usuarioId, sid));
        return Task.FromResult(true);
    }
}
