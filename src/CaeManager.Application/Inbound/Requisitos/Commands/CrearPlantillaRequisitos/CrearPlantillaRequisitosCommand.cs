using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;

/// <summary>
/// Crea una plantilla de requisitos del Tenant TCE (B-14) para una Actividad o un riesgo del catálogo base, un
/// Centro propio o las exigencias de un Cliente empresarial propio (D-15). Una sola activa por referencia.
/// </summary>
/// <param name="ReferenciaId">El Id de la Actividad, el riesgo, el Centro o la Empresa Cliente empresarial, según <paramref name="Tipo"/>.</param>
[AreaDelEncargo("TiposDocumento")]
public record CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos Tipo, Guid ReferenciaId) : ICommand<Guid>, IComandoInbound
{
    /// <summary>Solo requisitos activos. Las equivalencias documentales aprobadas y las excepciones se deciden en destino.</summary>
    public OrigenCopiaRequisitos? CopiarRequisitosDe { get; init; }
}

public sealed record OrigenCopiaRequisitos(Guid PlantillaId, Guid Version);

public class CrearPlantillaRequisitosCommandValidator : AbstractValidator<CrearPlantillaRequisitosCommand>
{
    public CrearPlantillaRequisitosCommandValidator()
    {
        RuleFor(c => c.Tipo).IsInEnum();
        RuleFor(c => c.ReferenciaId).NotEmpty();
        When(c => c.CopiarRequisitosDe is not null, () =>
        {
            RuleFor(c => c.CopiarRequisitosDe!.PlantillaId).NotEmpty();
            RuleFor(c => c.CopiarRequisitosDe!.Version).NotEmpty().WithMessage(PlantillaRequisitosErrores.MensajeVersionObligatoria);
        });
    }
}

internal static class ReferenciasDePlantilla
{
    // El selector Inbound y el alta comparten el criterio de Cliente empresarial incluso con acceso total,
    // cuando la cartera no filtra por el discriminador heredado.
    internal static IQueryable<Empresa> ClientesEmpresarialesParaPlantillas(this IEmpresasQueryContext contexto) =>
        contexto.Empresas.Where(e => e.EsCritico != null);
}

public class CrearPlantillaRequisitosCommandHandler(
    IPlantillaRequisitosRepository repositorio, ICatalogoBaseQueryContext catalogo, ICentrosQueryContext centros,
    IEmpresasQueryContext empresas, IAlcanceDatosService alcanceDatos, IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound,
    ITipoDocumentoRepository tipos)
    : IRequestHandler<CrearPlantillaRequisitosCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearPlantillaRequisitosCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        // La capacidad (GestionarInbound) la pide arriba IAutorizacionInbound (B-03); el alcance de cartera del
        // recurso lo decide PlantillaRequisitosAutorizacion con IAlcanceDatosService, del servicio del papel activo.
        // Fuera de la cartera, la referencia «no existe»: el mismo error que si no existiera.
        if (!await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(request.Tipo, request.ReferenciaId, alcanceDatos, cancellationToken))
            return Result.Fallo<Guid>(PlantillaRequisitosErrores.ReferenciaNoEncontrada);

        PlantillaRequisitos plantilla;
        try
        {
            switch (request.Tipo)
            {
                case TipoPlantillaRequisitos.PorActividad:
                    var actividad = await catalogo.CatalogoActividades.FirstOrDefaultAsync(a => a.Id == request.ReferenciaId, cancellationToken);
                    if (actividad is null)
                        return Result.Fallo<Guid>(PlantillaRequisitosErrores.ReferenciaNoEncontrada);
                    plantilla = PlantillaRequisitos.ParaActividad(actividad);
                    break;
                case TipoPlantillaRequisitos.PorRiesgo:
                    var riesgo = await catalogo.CatalogoRiesgos.FirstOrDefaultAsync(r => r.Id == request.ReferenciaId, cancellationToken);
                    if (riesgo is null)
                        return Result.Fallo<Guid>(PlantillaRequisitosErrores.ReferenciaNoEncontrada);
                    plantilla = PlantillaRequisitos.ParaRiesgo(riesgo);
                    break;
                case TipoPlantillaRequisitos.DeCentro:
                    if (!await centros.Centros.AnyAsync(c => c.Id == request.ReferenciaId, cancellationToken))
                        return Result.Fallo<Guid>(PlantillaRequisitosErrores.ReferenciaNoEncontrada);
                    plantilla = PlantillaRequisitos.ParaCentro(request.ReferenciaId);
                    break;
                case TipoPlantillaRequisitos.ExigenciasClienteEmpresarial:
                    if (!await empresas.ClientesEmpresarialesParaPlantillas().AnyAsync(e => e.Id == request.ReferenciaId, cancellationToken))
                        return Result.Fallo<Guid>(PlantillaRequisitosErrores.ReferenciaNoEncontrada);
                    plantilla = PlantillaRequisitos.ParaExigenciasDe(request.ReferenciaId);
                    break;
                default:
                    return Result.Fallo<Guid>(PlantillaRequisitosErrores.ReferenciaNoEncontrada);
            }
        }
        catch (InvalidOperationException ex)
        {
            return Result.Fallo<Guid>(PlantillaRequisitosErrores.Invalido(ex.Message));
        }

        // El índice único parcial lo respalda si dos altas se cruzan.
        if (await repositorio.ExisteActivaAsync(request.Tipo, request.ReferenciaId, cancellationToken))
            return Result.Fallo<Guid>(PlantillaRequisitosErrores.YaExiste);

        if (request.CopiarRequisitosDe is { } copia &&
            await CopiarAsync(copia, plantilla, cancellationToken) is { } error)
            return Result.Fallo<Guid>(error);

        repositorio.Agregar(plantilla);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito(plantilla.Id);
    }

    private async Task<Error?> CopiarAsync(OrigenCopiaRequisitos copia, PlantillaRequisitos destino, CancellationToken ct)
    {
        var origen = await repositorio.ObtenerPorIdAsync(copia.PlantillaId, ct);
        if (origen is null || !origen.Activa || origen.Tipo != destino.Tipo ||
            !await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(origen, alcanceDatos, ct))
            return PlantillaRequisitosErrores.NoEncontrada;
        if (copia.Version == Guid.Empty)
            return PlantillaRequisitosErrores.Invalido(PlantillaRequisitosErrores.MensajeVersionObligatoria);
        if (ConcurrenciaOptimista.Verificar(origen, copia.Version, "la plantilla de requisitos de origen") is { } conflicto)
            return conflicto;

        // Una retirada histórica no se puede reproducir por omisión ni deshacer de oficio al copiar.
        if (origen.Requisitos.Any(r => !r.Activo && r.NivelOrigen == NivelExigencia.N1))
            return PlantillaRequisitosErrores.Invalido("Revisa los requisitos legales retirados de la plantilla de origen.");

        foreach (var r in origen.Requisitos.Where(r => r.Activo))
        {
            var (tipo, requisitoBase, error) = await CargaRequisito.CargarAsync(tipos, catalogo, r.TipoDocumentoId, r.RequisitoBaseId, ct);
            if (error is not null)
                return error;

            var atributos = new AtributosRequisito(r.Origen, r.ModoVigencia, r.VigenciaMeses, r.ToleranciaDias,
                r.BloqueaAcceso, r.Criterio, r.SePideA, r.TiposContratacion, r.Equivalencias.ToArray(), r.AmbitoDocumento)
            {
                BloqueaPago = r.BloqueaPago,
                PeriodoLiquidacionSombra = r.PerfilLiquidacionSombra is { } perfil ? new(perfil, r.MesesAtrasLiquidacionSombra) : null,
                BaseNormativa = r.BaseNormativa,
                ReferenciaNormativa = r.ReferenciaNormativa
            };
            try
            {
                var nuevo = destino.AnadirRequisito(tipo!, requisitoBase, atributos);
                if (nuevo.Entidad != r.Entidad || nuevo.NivelOrigen != r.NivelOrigen)
                    return PlantillaRequisitosErrores.Invalido("Revisa la entidad y el nivel de exigencia de la plantilla de origen.");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return PlantillaRequisitosErrores.Invalido(ex.Message);
            }
        }
        return null;
    }
}
