using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Requisitos.Commands.CrearEquivalenciaDocumental;

/// <summary>
/// Declara que un tipo de documento del Tenant TCE cubre además un requisito de plantilla (IN-07). Ambos tipos deben estar
/// sin archivar para declarar la equivalencia y para que esta acredite mientras siga activa. Sobre un requisito de
/// nivel N1 (exigencia legal) no se declara: devuelve <see cref="EquivalenciaDocumentalErrores.SobreExigenciaLegal"/> sin
/// guardar nada, y solo después de comprobar capacidad, cartera y existencia del requisito.
/// </summary>
[AreaDelEncargo("TiposDocumento")]
public record CrearEquivalenciaDocumentalCommand(Guid TipoDocumentoId, Guid RequisitoId) : ICommand<Guid>, IComandoInbound;

public class CrearEquivalenciaDocumentalCommandValidator : AbstractValidator<CrearEquivalenciaDocumentalCommand>
{
    public CrearEquivalenciaDocumentalCommandValidator()
    {
        RuleFor(c => c.TipoDocumentoId).NotEmpty();
        RuleFor(c => c.RequisitoId).NotEmpty();
    }
}

public class CrearEquivalenciaDocumentalCommandHandler(
    IEquivalenciaDocumentalRepository equivalencias, IPlantillasRequisitosQueryContext plantillas, ITipoDocumentoRepository tipos,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CrearEquivalenciaDocumentalCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearEquivalenciaDocumentalCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var requisito = await plantillas.RequisitosPlantilla.FirstOrDefaultAsync(r => r.Id == request.RequisitoId, cancellationToken);
        var plantilla = requisito is null
            ? null
            : await plantillas.PlantillasRequisitos.FirstOrDefaultAsync(p => p.Id == requisito.PlantillaId, cancellationToken);
        // La capacidad (GestionarInbound) la pide arriba IAutorizacionInbound (B-03); el alcance de cartera lo decide la
        // plantilla del requisito con PlantillaRequisitosAutorizacion: cambiar qué cubre un requisito es cambiar la plantilla.
        if (requisito is null || plantilla is null
            || !await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(plantilla, alcanceDatos, cancellationToken))
            return Result.Fallo<Guid>(EquivalenciaDocumentalErrores.RequisitoNoEncontrado);

        // Un requisito N1 es una exigencia legal y no se cubre con otro documento (2026-12-05). Va después de la visibilidad, para
        // que un N1 fuera de la cartera siga respondiendo como inexistente, y antes de leer el tipo, para que no guarde nada.
        if (!EquivalenciaDocumental.AdmiteEquivalencias(requisito))
            return Result.Fallo<Guid>(EquivalenciaDocumentalErrores.SobreExigenciaLegal);

        // Retirar la plantilla no retira sus requisitos, así que la guarda del dominio (requisito activo) no lo ve.
        if (!plantilla.Activa)
            return Result.Fallo<Guid>(EquivalenciaDocumentalErrores.PlantillaRetirada);

        // Releído de la base: en Blazor Server un tipo ya rastreado podría seguir sin archivar aunque otro Gestor CAE lo archivara.
        var tipo = await tipos.ObtenerPorIdActualizadoAsync(request.TipoDocumentoId, cancellationToken);
        if (tipo is null)
            return Result.Fallo<Guid>(EquivalenciaDocumentalErrores.TipoDocumentoNoEncontrado);

        var tipoPropio = await tipos.ObtenerPorIdActualizadoAsync(requisito.TipoDocumentoId, cancellationToken);
        if (tipoPropio is null)
            return Result.Fallo<Guid>(EquivalenciaDocumentalErrores.TipoDocumentoNoEncontrado);
        if (tipoPropio.Archivado)
            return Result.Fallo<Guid>(EquivalenciaDocumentalErrores.Invalida(EquivalenciaDocumental.MensajeTipoArchivado));

        EquivalenciaDocumental equivalencia;
        try
        {
            equivalencia = EquivalenciaDocumental.Crear(tipo, requisito);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Result.Fallo<Guid>(EquivalenciaDocumentalErrores.Invalida(ex.Message));
        }

        // El índice único filtrado por Activa lo respalda si dos altas se cruzan: GuardarAltaAsync lo traduce al mismo error.
        if (await equivalencias.ExisteActivaAsync(tipo.Id, requisito.Id, cancellationToken))
            return Result.Fallo<Guid>(EquivalenciaDocumentalErrores.YaExiste);

        equivalencias.Agregar(equivalencia);
        if (!await equivalencias.GuardarAltaAsync(cancellationToken))
            return Result.Fallo<Guid>(EquivalenciaDocumentalErrores.YaExiste);

        return Result.Exito(equivalencia.Id);
    }
}
