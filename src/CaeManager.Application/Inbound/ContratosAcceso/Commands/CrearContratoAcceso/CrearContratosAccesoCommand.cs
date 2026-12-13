using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;

[AreaDelEncargo("ContratosAcceso")]
public record CrearContratosAccesoCommand(CrearContratoAccesoCommand Primero, IReadOnlyList<Guid> CentrosAdicionales)
    : ICommand<int>, IComandoInbound
{
    // Cada Centro exige las lecturas y el guardado del alta individual. Acotamos el tiempo con bloqueos hasta el COMMIT.
    public const int MaximoCentros = 25;

    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Inbound.ContratosAcceso.Recursos.ErroresAltaAgrupada", typeof(CrearContratosAccesoCommand).Assembly);

    internal static Error SeleccionInvalida => Error.Crear("ContratoAcceso.SeleccionInvalida",
        string.Format(Textos.GetString("CentrosDistintos")!, MaximoCentros));

    public IReadOnlyList<Guid> CentroIds => [Primero.CentroId, .. CentrosAdicionales];

    internal bool SeleccionValida() =>
        Primero is { CentroId: var id } && id != Guid.Empty && CentrosAdicionales is { Count: > 0 and < MaximoCentros }
        && !CentrosAdicionales.Contains(Guid.Empty) && CentroIds.Distinct().Count() == CentrosAdicionales.Count + 1;

    // Solo se devuelve la posición de la entrada, nunca datos obtenidos del Centro ni si existe.
    internal static Error FalloEnCentro(int indice, Error error) =>
        Error.Crear($"ContratoAcceso.AltaAgrupada.{indice}", error.Mensaje);

    public static int? IndiceDelFallo(Error error)
    {
        const string prefijo = "ContratoAcceso.AltaAgrupada.";
        return error.Codigo.StartsWith(prefijo, StringComparison.Ordinal)
            && int.TryParse(error.Codigo.AsSpan(prefijo.Length), out var indice) ? indice : null;
    }
}

public sealed class CrearContratosAccesoCommandValidator : AbstractValidator<CrearContratosAccesoCommand>
{
    public CrearContratosAccesoCommandValidator()
    {
        RuleFor(c => c.CentrosAdicionales).Must((c, _) => c.SeleccionValida())
            .WithMessage(_ => CrearContratosAccesoCommand.SeleccionInvalida.Mensaje);
        // Los demás campos son comunes. Conservamos los nombres que el formulario usa para señalar cada error.
        RuleFor(c => c.Primero).SetValidator(new CrearContratoAccesoCommandValidator()).OverridePropertyName(string.Empty);
    }
}

public sealed class CrearContratosAccesoCommandHandler(
    CrearContratoAccesoCommandHandler alta, ITransaccionDeComando transaccion, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CrearContratosAccesoCommand, Result<int>>
{
    public async Task<Result<int>> Handle(CrearContratosAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<int>(AutorizacionInboundErrores.SinCapacidad);

        if (!request.SeleccionValida())
            return Result.Fallo<int>(CrearContratosAccesoCommand.SeleccionInvalida);

        // El orden de los guardados determina el de los bloqueos, incluso si dos personas marcan los Centros al revés.
        var centros = request.CentroIds.Select((id, indice) => (id, indice)).OrderBy(c => c.id).ToArray();
        // La auditoría del alta permite comprobar un COMMIT sin respuesta antes de repetir los contratos.
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            foreach (var (id, indice) in centros)
            {
                var creado = await alta.Handle(request.Primero with { CentroId = id }, ct);
                if (creado.EsExitoso)
                    continue;

                return Result.Fallo(creado.Error.Codigo is "ContratoAcceso.CentroNoEncontrado" or "ContratoAcceso.CentroNoPerteneceACliente"
                    ? CrearContratosAccesoCommand.FalloEnCentro(indice, creado.Error)
                    : creado.Error);
            }
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsExitoso ? Result.Exito(centros.Length) : Result.Fallo<int>(resultado.Error);
    }
}
