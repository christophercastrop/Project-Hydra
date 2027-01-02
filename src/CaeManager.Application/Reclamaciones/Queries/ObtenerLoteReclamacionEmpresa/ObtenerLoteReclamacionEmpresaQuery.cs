using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Contactos;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionEmpresa;

/// <summary>
/// Agrupa por Empresa contraparte titular sus Documentos de ámbito Empresa
/// que vencen dentro de los próximos 3 meses o ya vencieron, para reclamarlos
/// en un único correo por Empresa — la mitad "documentos de empresa" del
/// selector tipo × ámbito (DEC-7, caso literal "todos los documentos de
/// empresa de una empresa").
///
/// Hermana de <c>ObtenerLoteReclamacionQuery</c>, no una variante suya: allí
/// el titular se DEDUCE recorriendo Trabajador→Asignación activa→Centro→
/// Cliente, porque un Documento de Trabajador no dice a quién hay que
/// reclamárselo; aquí el titular ES el propietario del documento
/// (<c>Documento.EmpresaId</c>), sin ningún salto intermedio. Mismos
/// criterios de reclamación (fecha propia o plazo de un Centro visible, sin filtrar por Estado)
/// y misma forma de salida.
///
/// El ámbito se comprueba contra el TipoDocumento y no contra
/// <c>Documento.Ambito</c>: esa propiedad se calcula en C# (no se traduce a
/// SQL) y además devuelve <c>Empresa</c> por descarte cuando las cinco anclas
/// están en null, así que usarla aquí dejaría entrar documentos huérfanos
/// como si fueran de empresa.
/// </summary>
/// <param name="EmpresaId">Null = todas las Empresas visibles (respetando IAlcanceDatosService); con valor = esa Empresa concreta.</param>
/// <param name="TipoDocumentoIds">Null = todos los tipos de documento de ámbito Empresa.</param>
/// <param name="IncluirPendientesSinFecha">
/// Añade lo que se pide sin vencimiento (documentos de Empresa que faltan y «Sin confirmar» sin fecha,
/// <see cref="LoteReclamacionEmpresaDto.PendientesSinFecha"/>). Falso por defecto: quien no lo pide ve lo de siempre.
/// </param>
/// <param name="EmpresaIds">Null = sin selección; con valor = solo esas Empresas, siempre dentro del alcance de gestión, y una lista vacía no devuelve ninguna. No se combina con <paramref name="EmpresaId"/>.</param>
[AreaDelEncargo("Reclamaciones")]
public record ObtenerLoteReclamacionEmpresaQuery(
    Guid? EmpresaId = null, IReadOnlyList<Guid>? TipoDocumentoIds = null, bool IncluirPendientesSinFecha = false,
    IReadOnlyList<Guid>? EmpresaIds = null)
    : IRequest<IReadOnlyList<LoteReclamacionEmpresaDto>>
{
    public Guid? CentroId { get; init; }
}

public class ObtenerLoteReclamacionEmpresaQueryValidator : AbstractValidator<ObtenerLoteReclamacionEmpresaQuery>
{
    public ObtenerLoteReclamacionEmpresaQueryValidator() =>
        RuleFor(q => q.EmpresaId)
            .Null()
            .When(q => q.EmpresaIds is not null)
            .WithMessage("Una selección de Empresas no se combina con una Empresa concreta.");
}

public record LoteReclamacionEmpresaDto(
    Guid EmpresaId,
    string RazonSocialEmpresa,
    DateTime? UltimaReclamacionFechaUtc,
    IReadOnlyList<DocumentoReclamableDto> Documentos,
    Guid? UltimaReclamacionConversacionId = null,
    IReadOnlyList<DestinatarioAgendaDto>? Destinatarios = null,
    IReadOnlyList<DocumentoPendienteDto>? PendientesSinFecha = null)
{
    public IReadOnlyList<Guid>? CentrosParaPlazos { get; init; }
}

public class ObtenerLoteReclamacionEmpresaQueryHandler(
    IConfiguracionQueryContext configuracionContext,
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IEmpresasQueryContext empresasContext,
    IReclamacionesQueryContext reclamacionesContext,
    IAlcanceDatosService alcanceDatos,
    IResolucionDestinatariosAgendaService resolucionDestinatarios,
    IPendientesDeReclamacionService pendientesDeReclamacion)
    : IRequestHandler<ObtenerLoteReclamacionEmpresaQuery, IReadOnlyList<LoteReclamacionEmpresaDto>>
{
    public async Task<IReadOnlyList<LoteReclamacionEmpresaDto>> Handle(
        ObtenerLoteReclamacionEmpresaQuery request, CancellationToken cancellationToken)
    {
        // Alcance de cartera de Empresas, no de Clientes: la existencia por
        // tenant no basta (CLAUDE.md § 14). null = rol sin restricción; lista
        // vacía = cartera todavía sin asignar, y entonces el Contains no deja
        // pasar nada, que es el fallo cerrado correcto.
        //
        // Y de GESTIÓN: reclamar es operar sobre la Empresa, no leer su
        // documentación, así que el rol Cliente (portal) no entra aunque la
        // contratista esté relacionada con su propio Cliente.
        var empresaIdsVisibles = await alcanceDatos.ObtenerEmpresaIdsParaGestionAsync(cancellationToken);

        var parametros = await configuracionContext.LeerVigenciaAsync(tiposDocumentoContext, cancellationToken);
        var hoy = DiaDeNegocio.Hoy();
        var documentos = documentosContext.Documentos.Operativos()
            .Where(d => d.EmpresaId != null && (request.EmpresaId == null || d.EmpresaId == request.EmpresaId))
            .Where(d => empresaIdsVisibles == null || empresaIdsVisibles.Contains(d.EmpresaId!.Value))
            .Where(d => request.TipoDocumentoIds == null || request.TipoDocumentoIds.Contains(d.TipoDocumentoId));
        if (request.EmpresaIds is { } empresaIds)
            documentos = documentos.Where(d => d.EmpresaId != null && empresaIds.Contains(d.EmpresaId.Value));

        IReadOnlyList<Guid>? centrosPedidos = request.CentroId is { } centroPedido ? [centroPedido] : null;
        var adelantos = await pendientesDeReclamacion.LeerAdelantosAsync(
            null, documentos, hoy, centrosPedidos, cancellationToken);
        var filas = await (
            from documento in documentos.Reclamables(hoy, adelantos)
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            where tipoDocumento.AmbitoAplicacion == AmbitoAplicacion.Empresa
            join empresa in empresasContext.Empresas on documento.EmpresaId!.Value equals empresa.Id
            select new
            {
                empresa.Id,
                empresa.RazonSocial,
                DocumentoId = documento.Id,
                TipoDocumentoId = tipoDocumento.Id,
                TipoDocumentoNombre = tipoDocumento.Nombre,
                documento.FechaVencimiento
            })
            .Distinct()
            .ToListAsync(cancellationToken);

        // Solo las de titular Empresa: una reclamación anterior a la MISMA
        // Empresa en posición de cliente (ClienteId) es otro asunto, con otros
        // documentos y otros destinatarios — mezclarlas mostraría "última
        // reclamación: hace 2 días" sobre algo que nunca se reclamó. Por lo
        // mismo quedan fuera las de documentos de sus Trabajadores, que también
        // llevan titular Empresa («Gestionar», ReclamacionDocumental.ParaEmpresaEmpleadora).
        var conDocumentosDeTrabajadores = DestinoDeReclamacionesEnviadasService.IdsConDocumentosDeTrabajadores(
            reclamacionesContext, documentosContext);
        var ultimasReclamaciones = await reclamacionesContext.ReclamacionesDocumentales
            .Where(r => r.EmpresaId != null && !conDocumentosDeTrabajadores.Contains(r.Id))
            .GroupBy(r => r.EmpresaId!.Value)
            .Select(g => new
            {
                EmpresaId = g.Key,
                Ultima = (DateTime?)g.Max(r => r.FechaEnvioUtc),
                ConversacionId = g.OrderByDescending(r => r.FechaEnvioUtc).Select(r => r.ConversacionId).FirstOrDefault()
            })
            .ToDictionaryAsync(x => x.EmpresaId, x => x, cancellationToken);

        var documentosPorEmpresa = filas
            .GroupBy(f => new { f.Id, f.RazonSocial })
            .Select(grupo => (
                Empresa: grupo.Key,
                Documentos: grupo
                    .Select(f =>
                    {
                        var centro = adelantos.ParaEmpresa(f.DocumentoId);
                        var fecha = centro?.Fecha ?? f.FechaVencimiento!.Value;
                        return new DocumentoReclamableDto(
                            f.DocumentoId, null, null, f.TipoDocumentoId, f.TipoDocumentoNombre, fecha,
                            DocumentoReclamableDto.EstadoAl(
                                fecha, f.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, parametros.Tolerancia(f.TipoDocumentoId)), centro);
                    })
                    .OrderBy(d => d.FechaVencimiento)
                    .ToList()))
            .Where(x => x.Documentos.Count > 0)
            .ToList();

        // Lo que se pide sin vencimiento, solo si el llamador lo pide: una Empresa que solo tiene eso también entra en el lote.
        var pendientesPorEmpresa = request.IncluirPendientesSinFecha
            ? (request.EmpresaIds is { } empresaIdsMarcadas
                ? await pendientesDeReclamacion.ListarDeSeleccionParaEmpresasAsync(empresaIdsMarcadas, request.TipoDocumentoIds, cancellationToken)
                : await pendientesDeReclamacion.ListarParaEmpresasAsync(request.EmpresaId, request.TipoDocumentoIds, cancellationToken))
                .ToDictionary(p => p.TitularId, p => p with
                {
                    Pendientes = [.. p.Pendientes.Where(d => d.DocumentoId is not { } id || !adelantos.ContainsKey(id))]
                })
            : new Dictionary<Guid, PendientesDeUnTitular>();

        var titulares = documentosPorEmpresa
            .Select(x => (Id: x.Empresa.Id, RazonSocial: x.Empresa.RazonSocial, x.Documentos))
            .Concat(pendientesPorEmpresa.Values
                .Where(p => documentosPorEmpresa.TrueForAll(x => x.Empresa.Id != p.TitularId))
                .Select(p => (Id: p.TitularId, RazonSocial: p.TitularNombre, Documentos: new List<DocumentoReclamableDto>())))
            .ToList();

        var tipoDocumentoIdsPorEmpresa = titulares
            .ToDictionary(
                x => x.Id,
                IReadOnlyList<Guid> (x) => x.Documentos.Select(d => d.TipoDocumentoId)
                    .Concat(pendientesPorEmpresa.GetValueOrDefault(x.Id)?.Pendientes.Select(p => p.TipoDocumentoId) ?? [])
                    .Distinct().ToList());

        var destinatariosPorEmpresa = await resolucionDestinatarios.ResolverParaEmpresasAsync(
            tipoDocumentoIdsPorEmpresa, cancellationToken);

        return titulares
            .Select(x =>
            {
                var ultima = ultimasReclamaciones.GetValueOrDefault(x.Id);
                return new LoteReclamacionEmpresaDto(
                    x.Id,
                    x.RazonSocial,
                    ultima?.Ultima,
                    x.Documentos,
                    ultima?.ConversacionId,
                    destinatariosPorEmpresa.GetValueOrDefault(x.Id, []),
                    pendientesPorEmpresa.GetValueOrDefault(x.Id)?.Pendientes ?? [])
                {
                    CentrosParaPlazos = centrosPedidos
                };
            })
            .OrderByDescending(r => r.Documentos.Any(d => d.Estado == EstadoDocumento.Vencido))
            .ThenBy(r => r.RazonSocialEmpresa)
            .ToList();
    }
}
