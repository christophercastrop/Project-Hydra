using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Commands.CrearCanalGestion;

/// <summary>
/// Alta de un acceso de gestión documental del Centro (Project-Hydra-Negocio/tecnico/docs/ux-audit/PLAN-EJECUCION-UX.md
/// § 0.6, Lote 0-E). Hasta ese lote la tabla no tenía ningún escritor — ni
/// Command ni seeder, solo la Query de lectura (Project-Hydra-Negocio/tecnico/ROADMAP.md, Fase "Canal de
/// gestión documental" § 1).
///
/// <see cref="ProveedorPlataformaCaeId"/> sustituye al antiguo
/// <c>NombrePlataforma</c> de texto libre (Lote 2-B, § Parte 2 (a)):
/// referencia el catálogo global, resuelto en la UI a partir de la URL antes
/// de llegar aquí — este Command solo valida que el Id exista.
///
/// El primer canal de un Centro se marca principal solo: un Centro con un
/// único acceso y "ninguno por defecto" no describe ninguna situación real.
/// </summary>
[AreaDelEncargo("Centros")]
public record CrearCanalGestionCommand(
    Guid CentroId,
    TipoCanalGestion Tipo,
    string EtiquetaProposito,
    Guid? ProveedorPlataformaCaeId,
    string? UrlAcceso,
    string? Usuario,
    string? Contrasena,
    string? EmailsDestinatarios,
    string? NombreContacto,
    string? Notas) : ICommand<Guid>, IEscrituraDeDatosDeCredencial
{
    // Solo un canal de Plataforma guarda usuario y contraseña: uno de correo los
    // descarta (el formulario puede enviarlos ocultos tras cambiar de tipo), y
    // una plataforma cuyo acceso se apunta después no escribe nada que proteger.
    bool IEscrituraDeDatosDeCredencial.EscribeDatosDeCredencial =>
        Tipo == TipoCanalGestion.Plataforma
        && (!string.IsNullOrEmpty(Usuario) || !string.IsNullOrEmpty(Contrasena));
}

public class CrearCanalGestionCommandValidator : AbstractValidator<CrearCanalGestionCommand>
{
    public CrearCanalGestionCommandValidator()
    {
        RuleFor(c => c.CentroId).NotEmpty();

        RuleFor(c => c.EtiquetaProposito)
            .NotEmpty().WithMessage("Describe para qué sirve este acceso (por ejemplo, «Gestión general»).")
            .MaximumLength(CanalGestionDocumental.LongitudMaximaEtiquetaProposito);

        RuleFor(c => c.ProveedorPlataformaCaeId)
            .NotEmpty().WithMessage("Elige la plataforma — resuélvela desde la URL de acceso o selecciónala manualmente.")
            .When(c => c.Tipo == TipoCanalGestion.Plataforma);

        // Una dirección demasiado larga no llega a mirarse. El tope de longitud vale para los dos tipos; el resto, solo para Plataforma.
        RuleFor(c => c.UrlAcceso)
            .Cascade(CascadeMode.Stop)
            .MaximumLength(CanalGestionDocumental.LongitudMaximaUrlAcceso)
            .Must(url => !CredencialesEnUrl.Contiene(url))
            .WithMessage(CredencialesEnUrl.MensajeDeRechazo)
            .When(c => c.Tipo == TipoCanalGestion.Plataforma, ApplyConditionTo.CurrentValidator);

        RuleFor(c => c.EmailsDestinatarios)
            .NotEmpty().WithMessage("Los correos de destino son obligatorios.")
            .MaximumLength(CanalGestionDocumental.LongitudMaximaEmailsDestinatarios)
            .When(c => c.Tipo == TipoCanalGestion.Email);

        RuleFor(c => c.NombreContacto).MaximumLength(CanalGestionDocumental.LongitudMaximaNombreContacto);
        RuleFor(c => c.Notas).MaximumLength(CanalGestionDocumental.LongitudMaximaNotas);
    }
}

public class CrearCanalGestionCommandHandler(
    ICanalGestionDocumentalRepository repositorio, IAlcanceDatosService alcanceDatos,
    IProveedoresPlataformaCaeQueryContext proveedoresContext, ICentrosQueryContext centrosContext,
    IAltaAcreditacionesPlataformaService altaAcreditaciones, IUnitOfWork unitOfWork,
    ISerializacionAltasAcreditacionEmpresa serializacionAltas,
    // Opcional solo mientras la PR #2104 cambia los tests que construyen este handler: el contenedor siempre lo resuelve
    // (InvalidadorAlcanceInerte por defecto, el AlcanceDatosService del circuito en la Web). Issue #2118.
    IInvalidadorAlcance? invalidadorAlcance = null)
    : IRequestHandler<CrearCanalGestionCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearCanalGestionCommand request, CancellationToken cancellationToken)
    {
        if (await ComprobarCentroAsync(request.CentroId, cancellationToken) is { } rechazo)
            return Result.Fallo<Guid>(rechazo);

        if (request.Tipo == TipoCanalGestion.Plataforma
            && !await proveedoresContext.ProveedoresPlataformaCae.AnyAsync(p => p.Id == request.ProveedorPlataformaCaeId, cancellationToken))
            return Result.Fallo<Guid>(Error.Crear("CanalGestion.ProveedorNoEncontrado", "No encontramos esta plataforma en el catálogo."));

        var existentes = await repositorio.ObtenerPorCentroAsync(request.CentroId, cancellationToken);

        var canal = request.Tipo == TipoCanalGestion.Plataforma
            ? CanalGestionDocumental.DePlataforma(
                request.CentroId, request.EtiquetaProposito, request.ProveedorPlataformaCaeId!.Value,
                request.UrlAcceso, request.Usuario, request.Contrasena, request.Notas)
            : CanalGestionDocumental.PorEmail(
                request.CentroId, request.EtiquetaProposito, request.EmailsDestinatarios!,
                request.NombreContacto, request.Notas);

        if (existentes.Count == 0)
            canal.MarcarComoPrincipal();

        // Un acceso de plataforma nuevo es un sitio más donde acreditar: los
        // Documentos que el Centro exige a quienes ya trabajan en él nacen
        // pendientes de subir a este acceso. Un acceso por correo no acredita.
        // Mismo SaveChangesAsync que el acceso. El de plataforma se serializa con
        // el alta de un Documento de Empresa (ver ISerializacionAltasAcreditacionEmpresa):
        // sin ello, las dos altas simultáneas se pierden el par entre sí.
        async Task<Result> GuardarAsync(CancellationToken ct)
        {
            repositorio.Agregar(canal);
            await altaAcreditaciones.AgregarPendientesAsync(new AltasConAcreditacion { Canales = [canal] }, ct);
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito();
        }

        var guardado = canal.Tipo == TipoCanalGestion.Plataforma
            ? await serializacionAltas.EjecutarAsync(async ct =>
            {
                // Bajo el candado se vuelve a decidir la Asignación de Cartera y la gestión CAE del Centro: pudieron
                // cambiar mientras se esperaba, y el alcance memoizado (en Blazor Server, el del circuito) es de antes;
                // se descarta, igual que en BloqueoRespuestaSugerida.ComprobarEnvioPorBuzonAsync (issue #2118).
                invalidadorAlcance?.Invalidar();
                if (await ComprobarCentroAsync(request.CentroId, ct) is { } rechazo)
                    return Result.Fallo(rechazo);
                return await GuardarAsync(ct);
            }, cancellationToken)
            : await GuardarAsync(cancellationToken);

        return guardado.EsExitoso ? Result.Exito(canal.Id) : Result.Fallo<Guid>(guardado.Error);
    }

    private async Task<Error?> ComprobarCentroAsync(Guid centroId, CancellationToken cancellationToken)
    {
        // Verificación de Ids ajenos — ver P0-1 de Project-Hydra-Negocio/MATURITY_REVIEW.md.
        // Alcance de gestión, no de lectura — ver IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync.
        if (!await alcanceDatos.CentroParaGestionVisibleAsync(centroId, cancellationToken))
            return Error.Crear("CanalGestion.CentroNoEncontrado", "No encontramos este centro.");

        // P1-X2: un Centro sin gestión CAE no recibe documentación, así que un
        // canal nuevo no tendría a qué servir. Los que ya tuviera se conservan.
        if (await centrosContext.Centros.AnyAsync(
                c => c.Id == centroId && c.GestionCae == ModalidadGestionCae.SinGestionCae, cancellationToken))
            return Error.Crear(
                "CanalGestion.CentroSinGestionCae", "Este centro no requiere gestión CAE: no necesita canales de gestión.");

        return null;
    }
}
