using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Archivos;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Documentos.Commands.ApuntarArchivoSubido;

/// <summary>
/// Apunta un archivo que una pantalla está a punto de escribir en el almacenamiento y que todavía no tiene Documento
/// (<see cref="ArchivoPendienteDeReferencia"/>). Va en su propia transacción y antes de escribir: si algo se cae después,
/// queda una fila sin archivo, que no molesta a nadie, y no un archivo sin fila. No se envía a mano: lo envía
/// <see cref="SubidaApuntada"/>.
/// </summary>
[AreaDelEncargo("Documentos")]
public record ApuntarArchivoSubidoCommand(string Clave) : ICommand;

public class ApuntarArchivoSubidoCommandValidator : AbstractValidator<ApuntarArchivoSubidoCommand>
{
    public ApuntarArchivoSubidoCommandValidator() =>
        RuleFor(c => c.Clave).NotEmpty().MaximumLength(ArchivoPendienteDeReferencia.LongitudMaximaClave);
}

public class ApuntarArchivoSubidoCommandHandler(ITenantActual tenantActual, IRegistroArchivosPendientes registro)
    : IRequestHandler<ApuntarArchivoSubidoCommand, Result>
{
    public async Task<Result> Handle(ApuntarArchivoSubidoCommand request, CancellationToken cancellationToken)
    {
        // La clave la genera el almacén con el mismo Tenant activo: otra carpeta no puede ser una subida de esta sesión.
        if (tenantActual.TenantId is not { } tenantId || !ClavesDeAlmacen.EsDeLaCarpetaDelTenant(request.Clave, tenantId))
            return Result.Fallo(Error.Crear("ArchivoSubido.OtraCarpeta", "No pudimos preparar la subida del archivo. Intenta nuevamente."));

        await registro.ApuntarAsync(tenantId, request.Clave, cancellationToken);
        return Result.Exito();
    }
}
