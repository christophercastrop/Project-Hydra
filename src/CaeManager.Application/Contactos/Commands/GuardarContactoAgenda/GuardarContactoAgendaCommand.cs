using CaeManager.Application.Common;
using CaeManager.Application.Contactos.Queries.ObtenerAgendaContactos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Contactos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Contactos.Commands.GuardarContactoAgenda;

/// <summary>
/// Alta y edición en el mismo Command: la pantalla es el mismo formulario y
/// la diferencia es un Id nulo o no. <paramref name="TipoDocumentoIds"/> llega
/// siempre completo (el conjunto entero de casillas marcadas), nunca como
/// "añade este" — ver <c>ContactoAgenda.EstablecerTiposDocumento</c>.
///
/// <para>
/// <paramref name="Notas"/> solo cuenta si difiere de <paramref name="NotasAlCargar"/> y quien guarda lee la nota según
/// <see cref="IPoliticaNotaInterna"/>. Quien no la lee guarda el resto de la ficha, y la nota queda intacta: ni la borra
/// lo que no vio ni la pisa a ciegas.
/// </para>
/// </summary>
[AreaDelEncargo("Contactos")]
public record GuardarContactoAgendaCommand(
    TipoPropietarioAgenda Tipo,
    Guid PropietarioId,
    Guid? ContactoId,
    string Nombre,
    string Email,
    string? Telefono,
    string? Cargo,
    string? Notas,
    bool EsPredeterminado,
    bool RecibeProgramacionVisitas,
    bool RecibeFacturacion,
    IReadOnlyList<Guid> TipoDocumentoIds,
    IReadOnlyList<RolContacto> Roles,
    string? NotasAlCargar = null) : ICommand<Guid>
{
    public IdiomaPreferido? Idioma { get; init; }
}

public class GuardarContactoAgendaCommandValidator : AbstractValidator<GuardarContactoAgendaCommand>
{
    private static readonly System.Resources.ResourceManager Errores = new(
        "CaeManager.Application.Contactos.Recursos.ErroresContactoAgenda", typeof(GuardarContactoAgendaCommandValidator).Assembly);

    private static string Mensaje(string clave) => Errores.GetString(clave) ?? throw new InvalidOperationException(clave);

    public GuardarContactoAgendaCommandValidator()
    {
        RuleFor(c => c.Idioma).IsInEnum();
        RuleFor(c => c.PropietarioId).NotEmpty().WithMessage("El contacto debe pertenecer a una entidad.");
        RuleFor(c => c.Nombre).NotEmpty().WithMessage("El nombre es obligatorio.")
            .MaximumLength(ContactoAgenda.LongitudMaximaNombre).WithMessage(_ => Mensaje("LongitudNombre"));
        RuleFor(c => c.Email)
            .NotEmpty().WithMessage("El email es obligatorio — la solicitud se envía siempre por correo.")
            .EmailAddress().WithMessage(_ => Mensaje("EmailInvalido"))
            .MaximumLength(ContactoAgenda.LongitudMaximaEmail).WithMessage(_ => Mensaje("LongitudEmail"));
        RuleFor(c => c.Telefono).MaximumLength(ContactoAgenda.LongitudMaximaTelefono).WithMessage(_ => Mensaje("LongitudTelefono"));
        RuleFor(c => c.Cargo).MaximumLength(ContactoAgenda.LongitudMaximaCargo).WithMessage(_ => Mensaje("LongitudCargo"));
        RuleFor(c => c.Notas).MaximumLength(ContactoAgenda.LongitudMaximaNotas).WithMessage(_ => Mensaje("LongitudNotas"));
    }
}

public class GuardarContactoAgendaCommandHandler(
    IContactoAgendaRepository repositorio,
    TiposDocumento.ITiposDocumentoQueryContext tiposDocumentoContext,
    IAlcanceDatosService alcanceDatos,
    IPoliticaNotaInterna politicaNotaInterna,
    ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork)
    : IRequestHandler<GuardarContactoAgendaCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(GuardarContactoAgendaCommand request, CancellationToken cancellationToken)
    {
        var visible = request.Tipo switch
        {
            TipoPropietarioAgenda.Cliente => await alcanceDatos.ClienteVisibleAsync(request.PropietarioId, cancellationToken),
            // Defensa en profundidad (REC-149): inalcanzable para el rol
            // Cliente vía AutorizacionEscrituraBehavior; alcance de gestión
            // como segunda barrera independiente.
            TipoPropietarioAgenda.Empresa => await alcanceDatos.EmpresaParaGestionVisibleAsync(request.PropietarioId, cancellationToken),
            TipoPropietarioAgenda.Subcontrata => await alcanceDatos.SubcontrataVisibleAsync(request.PropietarioId, cancellationToken),
            // Solo la rama Centro: alcance de gestión, como la rama Empresa (ver
            // IAlcanceDatosService.ObtenerCentroIdsParaGestionAsync). Las ramas
            // Cliente empresarial y Subcontrata siguen con el alcance de lectura.
            TipoPropietarioAgenda.Centro => await alcanceDatos.CentroParaGestionVisibleAsync(request.PropietarioId, cancellationToken),
            _ => false
        };

        if (!visible)
            return Result.Fallo<Guid>(Error.Crear("ContactoAgenda.SinAcceso", "No encontramos esta entidad."));

        // Los TipoDocumento llegan de casillas de la UI, así que se recargan y
        // revalidan aquí: un Id que no exista (o de otro tenant, invisible por
        // el filtro global) se descarta en vez de escribirse.
        var tipoDocumentoIdsValidos = request.TipoDocumentoIds.Count == 0
            ? []
            : await tiposDocumentoContext.TiposDocumento
                .Where(t => request.TipoDocumentoIds.Contains(t.Id))
                .Select(t => t.Id)
                .ToListAsync(cancellationToken);

        ContactoAgenda contacto;

        if (request.ContactoId is { } contactoId)
        {
            var existente = await repositorio.ObtenerPorIdAsync(contactoId, cancellationToken);
            if (existente is null || !PerteneceA(existente, request.Tipo, request.PropietarioId))
                return Result.Fallo<Guid>(Error.Crear("ContactoAgenda.NoEncontrado", "No encontramos este contacto."));

            existente.Actualizar(
                request.Nombre, request.Email, request.Telefono, request.Cargo,
                request.EsPredeterminado, request.RecibeProgramacionVisitas, request.RecibeFacturacion);
            contacto = existente;
        }
        else
        {
            contacto = request.Tipo switch
            {
                TipoPropietarioAgenda.Cliente => ContactoAgenda.DeCliente(
                    request.PropietarioId, request.Nombre, request.Email, request.Telefono, request.Cargo, notas: null,
                    request.EsPredeterminado, request.RecibeProgramacionVisitas, request.RecibeFacturacion),
                TipoPropietarioAgenda.Empresa => ContactoAgenda.DeEmpresa(
                    request.PropietarioId, request.Nombre, request.Email, request.Telefono, request.Cargo, notas: null,
                    request.EsPredeterminado, request.RecibeProgramacionVisitas, request.RecibeFacturacion),
                TipoPropietarioAgenda.Subcontrata => ContactoAgenda.DeSubcontrata(
                    request.PropietarioId, request.Nombre, request.Email, request.Telefono, request.Cargo, notas: null,
                    request.EsPredeterminado, request.RecibeProgramacionVisitas, request.RecibeFacturacion),
                _ => ContactoAgenda.DeCentro(
                    request.PropietarioId, request.Nombre, request.Email, request.Telefono, request.Cargo, notas: null,
                    request.EsPredeterminado, request.RecibeProgramacionVisitas, request.RecibeFacturacion)
            };

            repositorio.Agregar(contacto);
        }

        // El formulario reenvía la nota que cargó al abrir: si no la tocó, no pisa la que se fijó entre medias desde el panel.
        // Y quien no puede leerla tampoco la cambia: se ignora, como el contacto de emergencia en EditarFichaTrabajadorCommand.
        if ((request.Notas?.Trim() ?? string.Empty) != (request.NotasAlCargar?.Trim() ?? string.Empty)
            && await politicaNotaInterna.PuedeLeerAsync(cancellationToken))
            contacto.FijarNotas(request.Notas, await currentUserService.ObtenerUsuarioActualIdAsync(), DateTime.UtcNow);

        if (request.Idioma is { } idioma) contacto.FijarIdioma(idioma);
        contacto.EstablecerTiposDocumento(tipoDocumentoIdsValidos);
        contacto.EstablecerRoles(request.Roles);

        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito(contacto.Id);
    }

    internal static bool PerteneceA(ContactoAgenda contacto, TipoPropietarioAgenda tipo, Guid propietarioId) => tipo switch
    {
        TipoPropietarioAgenda.Cliente => contacto.ClienteId == propietarioId,
        TipoPropietarioAgenda.Empresa => contacto.EmpresaId == propietarioId,
        TipoPropietarioAgenda.Subcontrata => contacto.SubcontrataId == propietarioId,
        TipoPropietarioAgenda.Centro => contacto.CentroId == propietarioId,
        _ => false
    };
}
