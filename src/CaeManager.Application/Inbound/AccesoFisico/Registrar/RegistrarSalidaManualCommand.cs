using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ControlAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Registrar;

/// <summary>O0-3. La portería confirma la salida de una estancia concreta aunque ya no se pueda verificar el QR.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record RegistrarSalidaManualCommand(Guid CentroId, Guid EntradaId)
    : ICommand<RegistroAccesoDto>, IComandoInbound, IComandoDeControlAcceso
{
    /// <summary>Solo con confirmación expresa de portería y línea vigente. No registra una salida.</summary>
    public bool RectificarEntradaErronea { get; init; }
}

public sealed class RegistrarSalidaManualCommandValidator : AbstractValidator<RegistrarSalidaManualCommand>
{
    public RegistrarSalidaManualCommandValidator()
    {
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.EntradaId).NotEmpty();
    }
}

public sealed class RegistrarSalidaManualCommandHandler(
    IBitacoraAccesoQueryContext bitacora,
    IUsuarioControlAccesoCentroRepository centrosAsignados,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService usuario,
    IAutorizacionInbound autorizacionInbound,
    IRegistroAccesoRepository registros,
    ITransaccionDeComando transaccion,
    IInvalidadorAlcance invalidador,
    TimeProvider reloj)
    : IRequestHandler<RegistrarSalidaManualCommand, Result<RegistroAccesoDto>>
{
    public async Task<Result<RegistroAccesoDto>> Handle(RegistrarSalidaManualCommand request, CancellationToken cancellationToken)
    {
        async Task<Guid?> AutorizadoAsync(CancellationToken ct)
        {
            if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ControlarAcceso, ct)
                || await usuario.ObtenerUsuarioActualIdAsync() is not { } id)
                return null;

            var autorizado = await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, ct)
                ? await alcanceDatos.CentroVisibleAsync(request.CentroId, ct)
                : (await centrosAsignados.ObtenerDeUsuarioAsync(id, ct)).Any(a => a.CentroId == request.CentroId);
            return autorizado ? id : null;
        }

        if (await AutorizadoAsync(cancellationToken) is not { } usuarioId)
            return Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad);

        // El filtro del Tenant TCE y el Centro se aplican antes de resolver el sujeto del cerrojo.
        var entrada = await bitacora.RegistrosAcceso
            .Where(r => r.Id == request.EntradaId && r.Tipo == TipoRegistroAcceso.Entrada && r.CentroId == request.CentroId)
            .Select(r => new { r.TenantId, r.TenantOrigenId, r.TrabajadorOrigenId })
            .SingleOrDefaultAsync(cancellationToken);
        if (entrada is null)
            return Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);

        Result<RegistroAccesoDto> resultado = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);
        var clave = Guid.NewGuid();
        await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            await registros.BloquearDelTrabajadorEnCentroAsync(
                entrada.TenantId, request.CentroId, entrada.TenantOrigenId, entrada.TrabajadorOrigenId, ct);
            await centrosAsignados.BloquearDeUsuarioAsync(entrada.TenantId, usuarioId, ct);
            invalidador.Invalidar();
            if (await AutorizadoAsync(ct) != usuarioId)
                return resultado = Result.Fallo<RegistroAccesoDto>(AutorizacionInboundErrores.SinCapacidad);

            // Misma serialización que la salida con QR. Una lista antigua nunca cierra una nueva estancia.
            var ultima = await registros.UltimoDelTrabajadorEnCentroAsync(
                request.CentroId, entrada.TenantOrigenId, entrada.TrabajadorOrigenId, ct);
            if (ultima is not { Tipo: TipoRegistroAcceso.Entrada } || ultima.Id != request.EntradaId)
                return resultado = Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.SinEntradaAbierta);

            var sujeto = new RegistroAcceso.Sujeto(ultima.CredencialId, ultima.TenantOrigenId, ultima.TrabajadorOrigenId, ultima.SujetoNombre);
            var ahora = reloj.GetUtcNow().UtcDateTime;
            var movimiento = request.RectificarEntradaErronea
                ? RegistroAcceso.Rectificar(ultima, ahora, usuarioId, clave)
                : RegistroAcceso.RegistrarEnPorteria(ultima, TipoRegistroAcceso.Salida, MedioRegistroAcceso.Manual,
                    null, sujeto, VeredictoRegistroAcceso.NoAutorizado, ahora, usuarioId, clave, null);
            registros.Agregar(movimiento);
            return resultado = await registros.GuardarAsync(ct)
                ? Result.Exito(RegistradorAcceso.Dto(movimiento, yaRegistrado: false))
                : Result.Fallo<RegistroAccesoDto>(RegistroAccesoErrores.ClaveYaUsada);
        }, cancellationToken);
        return resultado;
    }
}
