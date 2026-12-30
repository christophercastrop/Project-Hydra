using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Contactos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Contactos.Queries.ObtenerAgendaContactos;

/// <summary>
/// Propietario de una agenda de contactos. Se pasa como par (tipo, id) en vez
/// de cuatro Guid? opcionales para que sea imposible pedir "la agenda de
/// nadie" o "la de dos dueños a la vez" desde el llamador.
/// </summary>
public enum TipoPropietarioAgenda
{
    Cliente,
    Empresa,
    Subcontrata,
    Centro
}

[AreaDelEncargo("Contactos")]
public record ObtenerAgendaContactosQuery(TipoPropietarioAgenda Tipo, Guid PropietarioId)
    : IRequest<IReadOnlyList<ContactoAgendaDto>>;

/// <param name="Notas">
/// Nota fija del contacto. Solo viaja a quien la lee según <see cref="IPoliticaNotaInterna"/>; null para el resto, y
/// ese null no significa «sin nota»: lo distingue <paramref name="NotaVisible"/>.
/// </param>
/// <param name="NotaVisible">
/// Si este lector tiene permitida la nota. Con false, la pantalla no la pinta ni ofrece editarla, porque guardaría sobre
/// un texto que no ha visto. Por defecto false, para que un DTO construido sin decidirlo falle cerrado.
/// </param>
public record ContactoAgendaDto(
    Guid Id,
    string Nombre,
    string Email,
    string? Telefono,
    string? Cargo,
    string? Notas,
    bool EsPredeterminado,
    bool RecibeProgramacionVisitas,
    bool RecibeFacturacion,
    IReadOnlyList<Guid> TipoDocumentoIds,
    IReadOnlyList<string> TipoDocumentoNombres,
    IReadOnlyList<RolContacto> Roles,
    bool NotaVisible = false)
{
    public IdiomaPreferido Idioma { get; init; }
}

public class ObtenerAgendaContactosQueryHandler(
    IContactosAgendaQueryContext contactosContext,
    TiposDocumento.ITiposDocumentoQueryContext tiposDocumentoContext,
    IAlcanceDatosService alcanceDatos,
    IPoliticaNotaInterna politicaNotaInterna)
    : IRequestHandler<ObtenerAgendaContactosQuery, IReadOnlyList<ContactoAgendaDto>>
{
    public async Task<IReadOnlyList<ContactoAgendaDto>> Handle(
        ObtenerAgendaContactosQuery request, CancellationToken cancellationToken)
    {
        // Alcance por el propietario: la agenda de un Cliente fuera de cartera
        // no se lee ni conociendo su Guid, igual que el resto de consultas
        // *PorId* (ver AlcanceDatosServiceExtensions).
        //
        // Rama Empresa en alcance de LECTURA es correcta (REC-149, se
        // queda): la agenda es el interlocutor de la contratista —
        // coordinación básica, análoga a la ficha de la Empresa, no la
        // cartera comercial de esa contratista.
        //
        // HALLAZGO SECUNDARIO, elevado y no corregido aquí (detectado en
        // revisión de Codex): el DTO no es solo nombre/email/teléfono/cargo
        // — también viajan RecibeFacturacion, RecibeProgramacionVisitas,
        // TipoDocumentoIds/Nombres y Roles, para las cuatro
        // TipoPropietarioAgenda por igual. No separo el DTO por audiencia
        // aquí porque redefinir qué campos ve el portal es una decisión de
        // producto (§14 del handoff) — ver RETURN PACKAGE de HO-149-01. Notas
        // ya no entra en ese hallazgo: la decide IPoliticaNotaInterna, abajo.
        var visible = request.Tipo switch
        {
            TipoPropietarioAgenda.Cliente => await alcanceDatos.ClienteVisibleAsync(request.PropietarioId, cancellationToken),
            TipoPropietarioAgenda.Empresa => await alcanceDatos.EmpresaVisibleAsync(request.PropietarioId, cancellationToken),
            TipoPropietarioAgenda.Subcontrata => await alcanceDatos.SubcontrataVisibleAsync(request.PropietarioId, cancellationToken),
            TipoPropietarioAgenda.Centro => await alcanceDatos.CentroVisibleAsync(request.PropietarioId, cancellationToken),
            _ => false
        };

        if (!visible) return [];

        // Se decide antes de leer para que el texto ni siquiera se proyecte a quien no lo lee (rol Cliente, Impersonación).
        var notaVisible = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);

        var contactos = await FiltrarPorPropietario(contactosContext.ContactosAgenda, request)
            .OrderByDescending(c => c.EsPredeterminado)
            .ThenBy(c => c.Nombre)
            .Select(c => new
            {
                c.Id,
                c.Nombre,
                c.Email,
                c.Idioma,
                c.Telefono,
                c.Cargo,
                Notas = notaVisible ? c.Notas : null,
                c.EsPredeterminado,
                c.RecibeProgramacionVisitas,
                c.RecibeFacturacion
            })
            .ToListAsync(cancellationToken);

        if (contactos.Count == 0) return [];

        var contactoIds = contactos.Select(c => c.Id).ToList();

        var vinculos = await (
            from vinculo in contactosContext.ContactosAgendaTiposDocumento
            where contactoIds.Contains(vinculo.ContactoAgendaId)
            join tipo in tiposDocumentoContext.TiposDocumento on vinculo.TipoDocumentoId equals tipo.Id
            select new { vinculo.ContactoAgendaId, vinculo.TipoDocumentoId, tipo.Nombre })
            .ToListAsync(cancellationToken);

        var vinculosPorContacto = vinculos.GroupBy(v => v.ContactoAgendaId).ToDictionary(g => g.Key, g => g.ToList());

        var roles = await contactosContext.ContactosAgendaRoles
            .Where(r => contactoIds.Contains(r.ContactoAgendaId))
            .Select(r => new { r.ContactoAgendaId, r.Rol })
            .ToListAsync(cancellationToken);
        var rolesPorContacto = roles.GroupBy(r => r.ContactoAgendaId).ToDictionary(g => g.Key, g => g.Select(r => r.Rol).ToList());

        return contactos.Select(c =>
        {
            var suyos = vinculosPorContacto.GetValueOrDefault(c.Id, []);
            return new ContactoAgendaDto(
                c.Id, c.Nombre, c.Email, c.Telefono, c.Cargo, c.Notas,
                c.EsPredeterminado, c.RecibeProgramacionVisitas, c.RecibeFacturacion,
                suyos.Select(v => v.TipoDocumentoId).ToList(),
                suyos.OrderBy(v => v.Nombre).Select(v => v.Nombre).ToList(),
                rolesPorContacto.GetValueOrDefault(c.Id, []),
                notaVisible)
            { Idioma = c.Idioma };
        }).ToList();
    }

    internal static IQueryable<ContactoAgenda> FiltrarPorPropietario(
        IQueryable<ContactoAgenda> consulta, ObtenerAgendaContactosQuery request) => request.Tipo switch
        {
            TipoPropietarioAgenda.Cliente => consulta.Where(c => c.ClienteId == request.PropietarioId),
            TipoPropietarioAgenda.Empresa => consulta.Where(c => c.EmpresaId == request.PropietarioId),
            TipoPropietarioAgenda.Subcontrata => consulta.Where(c => c.SubcontrataId == request.PropietarioId),
            TipoPropietarioAgenda.Centro => consulta.Where(c => c.CentroId == request.PropietarioId),
            _ => consulta.Where(_ => false)
        };
}
