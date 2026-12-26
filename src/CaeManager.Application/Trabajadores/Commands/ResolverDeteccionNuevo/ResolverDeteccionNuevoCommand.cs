using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Trabajadores;
using MediatR;

namespace CaeManager.Application.Trabajadores.Commands.ResolverDeteccionNuevo;

/// <summary>
/// Resuelve una DeteccionTrabajador de tipo Nuevo: si Crear es true, da de
/// alta al trabajador con los datos extraídos por IA (ver
/// DeteccionTrabajadoresService); si es false, simplemente se descarta —
/// p. ej. porque es un administrativo que no hace falta registrar en el
/// sistema (ver la petición original del usuario, Fase 36).
/// </summary>
[AreaDelEncargo("Trabajadores")]
public record ResolverDeteccionNuevoCommand(Guid DeteccionId, bool Crear) : ICommand;

public class ResolverDeteccionNuevoCommandHandler(
    IDeteccionTrabajadorRepository deteccionRepositorio,
    ITrabajadorRepository trabajadorRepositorio,
    IAlcanceDatosService alcanceDatos,
    ITransaccionDeComando transaccion,
    IUnitOfWork unitOfWork)
    : IRequestHandler<ResolverDeteccionNuevoCommand, Result>
{
    private const string MensajeDuplicado = "Ya existe un trabajador con este DNI — revisa el listado de trabajadores.";

    // En una transacción que bloquea la detección y su Documento, como ResolverDeteccionAusenteCommandHandler.
    public Task<Result> Handle(ResolverDeteccionNuevoCommand request, CancellationToken cancellationToken) =>
        transaccion.EjecutarAsync(ct => ResolverAsync(request, ct), cancellationToken);

    private async Task<Result> ResolverAsync(ResolverDeteccionNuevoCommand request, CancellationToken cancellationToken)
    {
        var deteccion = await deteccionRepositorio.ObtenerParaResolverAsync(request.DeteccionId, cancellationToken);
        if (deteccion is null || deteccion.Tipo != TipoDeteccion.Nuevo)
            return Result.Fallo(Error.Crear("Deteccion.NoEncontrada", "No encontramos esta detección."));

        // Defensa en profundidad (REC-149): inalcanzable para el rol Cliente
        // vía AutorizacionEscrituraBehavior; alcance de gestión como segunda
        // barrera independiente.
        if (!await alcanceDatos.EmpresaParaGestionVisibleAsync(deteccion.EmpresaId, cancellationToken))
            return Result.Fallo(Error.Crear("Deteccion.NoEncontrada", "No encontramos esta detección."));

        if (deteccion.Resuelta)
            return Result.Fallo(Error.Crear("Deteccion.YaResuelta", "Esta detección ya fue gestionada."));

        if (!request.Crear)
        {
            deteccion.Resolver("Descartado");
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return Result.Exito();
        }

        // Normalizado como lo guarda Trabajador.
        var dniNormalizado = CriterioDocumentoIdentidadTrabajador.Clasificar(deteccion.Dni).Normalizado ?? deteccion.Dni;
        if (await DocumentoIdentidadDuplicado.ComprobarAsync(
                trabajadorRepositorio, alcanceDatos, dniNormalizado, MensajeDuplicado, excluirId: null, cancellationToken) is { } duplicado)
            return Result.Fallo(Error.Crear("Deteccion.DniDuplicado", duplicado));

        Trabajador trabajador;
        try
        {
            trabajador = Trabajador.DeEmpresa(deteccion.EmpresaId, deteccion.Nombre, deteccion.Apellidos, deteccion.Dni);
        }
        catch (ArgumentException ex)
        {
            return Result.Fallo(Error.Crear("Deteccion.DatosInvalidos", $"Los datos detectados no son válidos ({ex.Message}) — puedes darlo de alta manualmente desde Trabajadores."));
        }

        trabajadorRepositorio.Agregar(trabajador);
        deteccion.Resolver("Creado");
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (IdentidadDuplicadaException choque) when (choque.Identidad == IdentidadUnica.DocumentoTrabajador)
        {
            return Result.Fallo(Error.Crear("Deteccion.DniDuplicado", await DocumentoIdentidadDuplicado.TrasChoqueAsync(
                trabajadorRepositorio, alcanceDatos, dniNormalizado, MensajeDuplicado, cancellationToken)));
        }

        return Result.Exito();
    }
}
