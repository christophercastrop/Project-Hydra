using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Commands.EditarCanalGestion;

/// <summary>
/// Edición de un acceso de gestión documental del Centro
/// (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md § 0.6, Lote 0-E). El <see cref="Tipo"/> no se edita:
/// Plataforma y Email no comparten campos, cambiarlo sería crear otro canal.
///
/// <see cref="ProveedorPlataformaCaeId"/> sustituye al antiguo
/// <c>NombrePlataforma</c> de texto libre (Lote 2-B, § Parte 2 (a)) — un
/// canal de Plataforma sin resolver (migrado desde el texto libre antiguo sin
/// match automático) no puede guardarse sin completarlo primero.
///
/// <see cref="CambiarCredenciales"/> existe porque la pantalla nunca muestra
/// el usuario/contraseña guardados (dato cifrado en reposo): sin este flag,
/// guardar cualquier otro cambio con los campos en blanco borraría en
/// silencio unas credenciales que el gestor no podía ver.
///
/// <see cref="CambiarUrlAcceso"/> existe por lo mismo: la lectura no devuelve una dirección que pueda llevar credenciales
/// (<c>CanalGestionResumenDto.UrlAccesoOculta</c>). Sin él se conserva la guardada y <see cref="UrlAcceso"/> no se usa ni se valida; con él,
/// se cambia por <see cref="UrlAcceso"/>, o se vacía si es <c>null</c>.
///
/// <see cref="MotivoDelCambio"/> es obligatorio cuando cambia la Plataforma CAE que el acceso ya tenía: quien la cambia
/// dice si corrige una mal puesta (lo anotado en sus acreditaciones se conserva) o si el Centro ha pasado a otra (todas
/// las de Documentos no sustituidos vuelven a Pendiente de subir). Poner la que faltaba no es un cambio.
/// </summary>
[AreaDelEncargo("Centros")]
public record EditarCanalGestionCommand(
    Guid Id,
    string EtiquetaProposito,
    Guid? ProveedorPlataformaCaeId,
    string? UrlAcceso,
    string? EmailsDestinatarios,
    string? NombreContacto,
    string? Notas,
    bool CambiarCredenciales = false,
    string? Usuario = null,
    string? Contrasena = null,
    Guid Version = default,
    bool CambiarUrlAcceso = false,
    MotivoCambioDeProveedor? MotivoDelCambio = null) : ICommand, IEscrituraDeDatosDeCredencial
{
    // Sin CambiarCredenciales el handler no toca usuario ni contraseña; con él,
    // también borrarlas (los dos campos vacíos) es escribir la credencial.
    bool IEscrituraDeDatosDeCredencial.EscribeDatosDeCredencial => CambiarCredenciales;
}

public class EditarCanalGestionCommandValidator : AbstractValidator<EditarCanalGestionCommand>
{
    public EditarCanalGestionCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();

        RuleFor(c => c.EtiquetaProposito)
            .NotEmpty().WithMessage("Describe para qué sirve este acceso (por ejemplo, «Gestión general»).")
            .MaximumLength(CanalGestionDocumental.LongitudMaximaEtiquetaProposito);

        // Sin CambiarUrlAcceso la dirección recibida no se usa: tampoco se valida. Con ella, una demasiado larga no llega a mirarse.
        RuleFor(c => c.UrlAcceso)
            .Cascade(CascadeMode.Stop)
            .MaximumLength(CanalGestionDocumental.LongitudMaximaUrlAcceso)
            .Must(url => !CredencialesEnUrl.Contiene(url))
            .WithMessage(CredencialesEnUrl.MensajeDeRechazo)
            .When(c => c.CambiarUrlAcceso);
        RuleFor(c => c.EmailsDestinatarios).MaximumLength(CanalGestionDocumental.LongitudMaximaEmailsDestinatarios);
        RuleFor(c => c.NombreContacto).MaximumLength(CanalGestionDocumental.LongitudMaximaNombreContacto);
        RuleFor(c => c.Notas).MaximumLength(CanalGestionDocumental.LongitudMaximaNotas);
        RuleFor(c => c.MotivoDelCambio).IsInEnum();
    }
}

public class EditarCanalGestionCommandHandler(
    ICanalGestionDocumentalRepository repositorio, IAlcanceDatosService alcanceDatos,
    IProveedoresPlataformaCaeQueryContext proveedoresContext,
    IAcreditacionesDelCanal acreditaciones, IUnitOfWork unitOfWork)
    : IRequestHandler<EditarCanalGestionCommand, Result>
{
    public async Task<Result> Handle(EditarCanalGestionCommand request, CancellationToken cancellationToken)
    {
        var canal = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        // Alcance de gestión, no de lectura — ver IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync.
        if (canal is null || !await alcanceDatos.CentroParaGestionVisibleAsync(canal.CentroId, cancellationToken))
            return Result.Fallo(Error.Crear("CanalGestion.NoEncontrado", "No encontramos este acceso."));

        if (ConcurrenciaOptimista.Verificar(canal, request.Version, "este acceso") is { } conflicto)
            return Result.Fallo(conflicto);

        if (canal.Tipo == TipoCanalGestion.Plataforma)
        {
            if (request.ProveedorPlataformaCaeId is not { } proveedorId)
                return Result.Fallo(Error.Crear("CanalGestion.PlataformaRequerida", "Elige la plataforma — resuélvela desde la URL de acceso o selecciónala manualmente."));

            if (!await proveedoresContext.ProveedoresPlataformaCae.AnyAsync(p => p.Id == proveedorId, cancellationToken))
                return Result.Fallo(Error.Crear("CanalGestion.ProveedorNoEncontrado", "No encontramos esta plataforma en el catálogo."));

            var cambiaDePlataforma = canal.ProveedorPlataformaCaeId is { } anterior && anterior != proveedorId;
            if (cambiaDePlataforma && request.MotivoDelCambio is null)
                return Result.Fallo(Error.Crear("CanalGestion.MotivoDelCambioRequerido",
                    "Indica si corriges una plataforma mal puesta o si el Centro ha cambiado de plataforma."));

            canal.ActualizarPlataforma(request.EtiquetaProposito, proveedorId,
                request.CambiarUrlAcceso ? request.UrlAcceso : canal.UrlAcceso, request.Notas);

            if (cambiaDePlataforma)
            {
                var motivo = request.MotivoDelCambio!.Value;
                canal.AnotarCambioDeProveedor(motivo);
                if (motivo == MotivoCambioDeProveedor.CambioDePlataforma)
                    await acreditaciones.ReiniciarPorCambioDePlataformaAsync(canal.Id, cancellationToken);
            }

            if (request.CambiarCredenciales)
                canal.ActualizarCredenciales(request.Usuario, request.Contrasena);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.EmailsDestinatarios))
                return Result.Fallo(Error.Crear("CanalGestion.EmailsRequeridos", "Los correos de destino son obligatorios."));

            canal.ActualizarEmail(request.EtiquetaProposito, request.EmailsDestinatarios, request.NombreContacto, request.Notas);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Exito();
    }
}
