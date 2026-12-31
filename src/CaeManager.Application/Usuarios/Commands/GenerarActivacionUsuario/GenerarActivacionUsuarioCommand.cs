using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Commands.CrearOperadorCaeExterno;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Usuarios.Commands.GenerarActivacionUsuario;

/// <summary>
/// Genera un token nuevo para una cuenta pendiente. Por Id solo opera en el Tenant
/// activo. Desde Plataforma solo permite continuar el alta inicial con la autorización
/// y las restricciones de <see cref="ReemisionInicialPorPlataforma"/>.
///
/// <para>
/// Se revalida contra la cuenta recién leída, no contra la fila con la que se
/// pulsó el menú: si la persona completó su activación entretanto, emitir el
/// enlace mostraría a quien administra un token de restablecimiento válido para
/// una cuenta que ya tiene contraseña. Para esa cuenta el canal es «olvidé mi
/// contraseña».
/// </para>
///
/// <para>
/// Emitir el enlace nuevo deja sin valor el anterior y queda auditado sobre la
/// cuenta: lo hace el puerto en la misma escritura
/// (<see cref="IGestionCuentasUsuario.GenerarTokenActivacionAsync"/>), no este handler.
/// </para>
/// </summary>
[AreaDelEncargo("Usuarios")]
public record GenerarActivacionUsuarioCommand(Guid UsuarioId) : ICommand<ActivacionEmitida>
{
    // La administración global no elige un Id de cuenta. Se resuelve en la organización
    // y nunca se cae a la vía ordinaria si falla la autorización de Plataforma.
    public ActivacionInicial? Inicial { get; private init; }

    public static GenerarActivacionUsuarioCommand DesdePlataforma(string organizacion, string correo) =>
        new(Guid.Empty) { Inicial = new(organizacion, correo) };

    public sealed record ActivacionInicial(string Organizacion, string Correo)
    {
        public override string ToString() => nameof(ActivacionInicial);
    }
}

public class GenerarActivacionUsuarioCommandHandler(
    IGestionCuentasUsuario cuentas,
    ICurrentUserService currentUserService,
    ITenantActual tenantActual,
    IEncargoDeAdministracionActual? encargoActual = null,
    ReemisionInicialPorPlataforma? plataforma = null)
    : IRequestHandler<GenerarActivacionUsuarioCommand, Result<ActivacionEmitida>>
{
    public static readonly Error YaActivada = Error.Crear(
        "Usuarios.YaActivada", "Esta cuenta ya no está pendiente de activación; recargamos la lista.");

    public async Task<Result<ActivacionEmitida>> Handle(GenerarActivacionUsuarioCommand request, CancellationToken cancellationToken)
    {
        if (request.Inicial is { } inicial)
            return plataforma is not null && request.UsuarioId == Guid.Empty
                ? await plataforma.EmitirAsync(inicial, cancellationToken)
                : Result.Fallo<ActivacionEmitida>(AutoridadSobreCuentas.SinAutoridad);

        if (!await AutoridadSobreCuentas.PuedeGestionarCuentasAsync(currentUserService))
            return Result.Fallo<ActivacionEmitida>(AutoridadSobreCuentas.SinAutoridad);

        var cuenta = await cuentas.ObtenerAsync(request.UsuarioId, cancellationToken);
        if (cuenta is null)
            return Result.Fallo<ActivacionEmitida>(Error.Crear("Usuarios.CuentaInexistente", "Esta cuenta ya no existe."));
        if (!cuenta.EsPropiaDelTenantActual)
            return Result.Fallo<ActivacionEmitida>(AutoridadSobreCuentas.NoEncontrado);

        // Regenerar el enlace de activación de un Administrador pendiente equivale a
        // quedarse con su cuenta: quien lo pide recibe el enlace.
        var destinoIntocable = CuentasConRolDePropiedad.VerificarDestino(
            cuenta.Roles, await currentUserService.ObtenerTenantOrigenIdAsync(), tenantActual.TenantId,
            await RolesReservadosAlTenantDeOrigen.ActuaConAutoridadDePropiedadAsync(encargoActual));
        if (destinoIntocable.EsFallido)
            return Result.Fallo<ActivacionEmitida>(destinoIntocable.Error);

        // Y dentro de su Tenant de origen, solo un Administrador (decisión del 2026-10-30).
        var activacionAdministrador = await AutoridadSobreCuentas.VerificarActivacionDeCuentaAdministradorAsync(
            cuenta.Roles, currentUserService);
        if (activacionAdministrador.EsFallido)
            return Result.Fallo<ActivacionEmitida>(activacionAdministrador.Error);

        if (!cuenta.PendienteActivacion)
            return Result.Fallo<ActivacionEmitida>(YaActivada);

        var token = await cuentas.GenerarTokenActivacionAsync(request.UsuarioId, cancellationToken);

        // Se activó entre la comprobación de arriba y la emisión: mismo desenlace.
        return token.EsFallido && token.Error.Codigo == AutoridadSobreCuentas.YaNoPendiente.Codigo
            ? Result.Fallo<ActivacionEmitida>(YaActivada)
            : token;
    }
}
