using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Commands.AnadirAliasCentro;

/// <summary>
/// Apunta otro nombre de un Centro, o un nombre parecido con el que no hay que confundirlo. Solo lo llama una persona:
/// ninguna detección automática guarda nombres.
///
/// <para>
/// <b>Quién puede.</b> El mismo criterio que <c>GuardarNotaInternaCentroCommand</c>: rol con escritura
/// (<c>AutorizacionEscrituraBehavior</c>) y alcance de <b>gestión</b> sobre el Centro (para un Gestor CAE, su Asignación
/// de Cartera). A quien no lo tiene se le responde lo mismo que si el Centro no existiera.
/// </para>
///
/// Repetir un nombre ya apuntado con la misma clase no hace nada y responde éxito.
/// </summary>
[AreaDelEncargo("Centros")]
public record AnadirAliasCentroCommand(Guid CentroId, string Texto, ClaseAliasCentro Clase, OrigenAliasCentro Origen) : ICommand;

public class AnadirAliasCentroCommandValidator : AbstractValidator<AnadirAliasCentroCommand>
{
    public AnadirAliasCentroCommandValidator()
    {
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.Clase).IsInEnum();
        RuleFor(c => c.Origen).IsInEnum();

        RuleFor(c => c.Texto)
            .Must(t => CentroAlias.EsSuficiente(CentroAlias.Normalizar(t)))
            .WithMessage($"Escribe el nombre, con al menos {CentroAlias.MinimoLetrasONumeros} letras o números.")
            .Must(t => (t?.Trim().Length ?? 0) <= CentroAlias.LongitudMaximaTexto
                && CentroAlias.Normalizar(t).Length <= CentroAlias.LongitudMaximaTexto)
            .WithMessage($"El nombre no puede superar {CentroAlias.LongitudMaximaTexto} caracteres.");
    }
}

public class AnadirAliasCentroCommandHandler(
    ICentroRepository centros,
    ICentroAliasRepository repositorio,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<AnadirAliasCentroCommand, Result>
{
    public async Task<Result> Handle(AnadirAliasCentroCommand request, CancellationToken cancellationToken)
    {
        var centro = await centros.ObtenerPorIdAsync(request.CentroId, cancellationToken);
        if (centro is null || !await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Centro.NoEncontrado", "No encontramos este centro."));

        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(Error.Crear("CentroAlias.SinAutor", "No pudimos identificar quién apunta el nombre."));

        var normalizado = CentroAlias.Normalizar(request.Texto);
        if (normalizado == CentroAlias.Normalizar(centro.Nombre))
            return Result.Fallo(Error.Crear("CentroAlias.EsElNombre", "Ese ya es el nombre del Centro."));

        var actuales = await repositorio.ListarPorCentroAsync(centro.Id, cancellationToken);
        if (actuales.FirstOrDefault(a => a.TextoNormalizado == normalizado) is { } existente)
        {
            return existente.Clase == request.Clase
                ? Result.Exito()
                : Result.Fallo(Error.Crear(
                    "CentroAlias.Contradictorio",
                    existente.Clase == ClaseAliasCentro.NoConfundir
                        ? "Ese nombre está apuntado como «no confundir con». Quítalo primero si de verdad es este Centro."
                        : "Ese nombre está apuntado como otro nombre de este Centro. Quítalo primero si no lo es."));
        }

        if (actuales.Count >= CentroAlias.MaximoPorCentro)
            return Result.Fallo(Error.Crear(
                "CentroAlias.Demasiados", $"Un Centro admite {CentroAlias.MaximoPorCentro} nombres como máximo. Quita alguno que ya no uses."));

        repositorio.Agregar(new CentroAlias(centro.Id, request.Texto, request.Clase, request.Origen, usuarioId, DateTime.UtcNow));
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (excepcion.InnerException is DbException { SqlState: ViolacionDeUnicidad })
        {
            // Otra persona apuntó ese nombre a la vez. No se da por hecho: puede haberlo apuntado con la otra clase.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(Error.Crear(
                "CentroAlias.ApuntadoALaVez", "Otra persona acaba de apuntar ese nombre. Vuelve a abrir la ficha para verlo."));
        }

        return Result.Exito();
    }

    // DbException y no PostgresException: Application no depende de Npgsql (FronterasDeCapaTests).
    private const string ViolacionDeUnicidad = "23505";
}
