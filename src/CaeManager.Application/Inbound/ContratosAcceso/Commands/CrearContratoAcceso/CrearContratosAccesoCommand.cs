using System.Resources;
using CaeManager.Domain.Inbound.ContratosAcceso;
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
    /// <summary>Cada Centro tiene su elección. Las notas y el periodo de Participación nunca se replican entre Centros.</summary>
    public IReadOnlyDictionary<Guid, EleccionDelCentro> PorCentro { get; init; } = new Dictionary<Guid, EleccionDelCentro>();

    // Cada Centro exige las lecturas y el guardado del alta individual. Acotamos el tiempo con bloqueos hasta el COMMIT.
    public const int MaximoCentros = 25;

    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Inbound.ContratosAcceso.Recursos.ErroresAltaAgrupada", typeof(CrearContratosAccesoCommand).Assembly);

    internal static Error SeleccionInvalida => Error.Crear("ContratoAcceso.SeleccionInvalida",
        string.Format(Textos.GetString("CentrosDistintos")!, MaximoCentros));

    public IReadOnlyList<Guid> CentroIds => [Primero.CentroId, .. CentrosAdicionales];

    /// <summary>El alta individual de un Centro, con lo elegido para él.</summary>
    internal CrearContratoAccesoCommand ParaElCentro(Guid centroId) => PorCentro.TryGetValue(centroId, out var eleccion)
        ? Primero with
        {
            CentroId = centroId,
            Requisitos = eleccion.Requisitos,
            Periodo = eleccion.Periodo,
            Notas = eleccion.Notas ?? NotaDelPropio(centroId, eleccion.AsignarAContratoGeneralId),
            AsignarAContratoGeneralId = eleccion.AsignarAContratoGeneralId,
            // Un Centro tiene un solo contrato general: donde ya lo hay, el nuevo es propio de la Empresa contratista.
            ComoContratoGeneral = Primero.ComoContratoGeneral && eleccion is { AsignarAContratoGeneralId: null, YaTieneContratoGeneral: false }
        }
        : Primero with { CentroId = centroId, Periodo = centroId == Primero.CentroId ? Primero.Periodo : null, Notas = NotaDelPropio(centroId, Primero.AsignarAContratoGeneralId) };

    // En el formulario anterior la nota era del contrato propio. Nunca pasa al general, aunque se eligiera primero.
    private string? NotaDelPropio(Guid centroId, Guid? general) =>
        general is null && Primero.AsignarAContratoGeneralId is null && Primero.Notas is not null
            && CentroIds.FirstOrDefault(id => PorCentro.GetValueOrDefault(id)?.AsignarAContratoGeneralId is null) == centroId
            ? Primero.Notas : null;

    internal bool SeleccionValida() =>
        Primero is { CentroId: var id } && id != Guid.Empty && CentrosAdicionales is { Count: > 0 and < MaximoCentros }
        && PorCentro is not null && PorCentro.All(c => c.Value is not null && CentroIds.Contains(c.Key))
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

/// <summary>Contrato general elegido, notas, periodo de Participación y requisitos de un Centro de Trabajo.</summary>
public sealed record EleccionDelCentro(Guid? AsignarAContratoGeneralId = null)
{
    /// <summary>El contrato de este Centro no se crea como general aunque se haya pedido para los demás.</summary>
    public bool YaTieneContratoGeneral { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Notas { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PeriodoEnGeneral? Periodo { get; init; }

    public RequisitosDelAlta Requisitos { get; init; } = new();
}

public sealed class CrearContratosAccesoCommandValidator : AbstractValidator<CrearContratosAccesoCommand>
{
    public CrearContratosAccesoCommandValidator()
    {
        RuleFor(c => c.CentrosAdicionales).Must((c, _) => c.SeleccionValida())
            .WithMessage(_ => CrearContratosAccesoCommand.SeleccionInvalida.Mensaje);
        When(c => c.SeleccionValida(), () =>
        {
            RuleForEach(c => c.PorCentro).ChildRules(c =>
            {
                c.RuleFor(x => x.Value.Notas).MaximumLength(ContratoAcceso.LongitudMaximaNotas);
                c.RuleFor(x => x.Value.Requisitos).NotNull().SetValidator(new RequisitosDelAltaValidator());
            });
        });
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
        var huella = IdentidadAltaContrato.HuellaDelGrupo(request);
        // La auditoría del alta permite comprobar un COMMIT sin respuesta antes de repetir los contratos.
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            for (var posicion = 0; posicion < centros.Length; posicion++)
            {
                var (id, indice) = centros[posicion];
                var creado = await alta.CrearAsync(request.ParaElCentro(id), indice, new IdentidadAltaContrato(posicion, huella), ct);
                if (creado.EsFallido)
                    return Result.Fallo(creado.Error);
            }
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsExitoso ? Result.Exito(centros.Length) : Result.Fallo<int>(resultado.Error);
    }
}
