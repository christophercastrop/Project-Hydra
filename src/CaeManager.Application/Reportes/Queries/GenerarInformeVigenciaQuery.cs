using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Application.Asignaciones;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Reportes.Queries;

/// <summary>
/// Generaliza ObtenerReporteDocumentosQuery con alcance (Reportes TALVEG.dc.html,
/// pestañas "Vigencia documental"/"Incidencias" de la Biblioteca): son el
/// MISMO informe, "Incidencias" es "Vigencia documental" con
/// <see cref="IncluirVigentes"/> en falso — el propio mockup describe
/// Incidencias como "vencidos, rechazos de portal y bloqueos del periodo",
/// pero ni rechazo de portal ni bloqueo de periodo existen como concepto de
/// dominio en ningún sitio; el único dato real detrás de "Incidencias" es
/// Vencido/Urgente, así que el informe solo promete eso.
///
/// Devuelve <c>null</c> cuando el Cliente/Centro pedido cae fuera de la
/// cartera del usuario — mismo criterio que las consultas <c>*PorId*</c>
/// (ver <see cref="AlcanceDatosServiceExtensions"/>): se comporta igual que
/// "no existe", nunca como un error explícito que confirme que la fila sí
/// está ahí.
/// </summary>
[AreaDelEncargo("Reportes")]
public record GenerarInformeVigenciaQuery(Guid? ClienteId, Guid? CentroId, bool IncluirVigentes)
    : IRequest<InformeVigenciaDto?>;

public record InformeVigenciaDto(string Alcance, IReadOnlyList<FilaReporteDocumentoDto> Filas);

public record FilaReporteDocumentoDto(
    Guid DocumentoId,
    string TrabajadorNombre,
    string EmpresaRazonSocial,
    string TipoDocumentoNombre,
    DateOnly? FechaVencimiento,
    EstadoDocumento Estado);

public class GenerarInformeVigenciaQueryHandler(
    IConfiguracionQueryContext configuracionContext, IDocumentosQueryContext documentosContext,
    IEmpresasQueryContext empresasContext,
    ITiposDocumentoQueryContext tiposDocumentoContext, ITrabajadoresQueryContext trabajadoresContext,
    IAsignacionesQueryContext asignacionesContext, ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos)
    : IRequestHandler<GenerarInformeVigenciaQuery, InformeVigenciaDto?>
{
    public async Task<InformeVigenciaDto?> Handle(GenerarInformeVigenciaQuery request, CancellationToken cancellationToken)
    {
        // El alcance pedido llega por query string (/reportes/vigencia.pdf?clienteId=…),
        // no solo por el selector de la página: sin esta comprobación, cualquier
        // usuario con acceso a Reportes podía pedir el informe de un Cliente
        // ajeno con solo conocer su Guid.
        if (request.CentroId is { } centroPedido && !await alcanceDatos.CentroVisibleAsync(centroPedido, cancellationToken))
            return null;
        if (request.ClienteId is { } clientePedido && !await alcanceDatos.ClienteVisibleAsync(clientePedido, cancellationToken))
            return null;

        var parametros = await configuracionContext.LeerVigenciaAsync(tiposDocumentoContext, cancellationToken);
        var hoy = DiaDeNegocio.Hoy();

        // El alcance por cliente/centro se resuelve por asignación activa —
        // un Trabajador puede tener Documentos aunque hoy no esté asignado a
        // ningún centro de este Cliente, y ese Documento no pertenece al
        // alcance que se está pidiendo.
        IQueryable<Guid>? trabajadorIdsEnAlcance = null;
        if (request.CentroId is { } centroId)
            trabajadorIdsEnAlcance = asignacionesContext.Asignaciones.Where(a => a.FechaBaja == null && a.CentroId == centroId).Select(a => a.TrabajadorId);
        else if (request.ClienteId is { } clienteId)
            trabajadorIdsEnAlcance =
                from a in asignacionesContext.Asignaciones
                join c in centrosContext.Centros on a.CentroId equals c.Id
                where a.FechaBaja == null && c.ClienteId == clienteId
                select a.TrabajadorId;
        else if (await alcanceDatos.ObtenerClienteIdsVisiblesAsync(cancellationToken) is { } clienteIdsVisibles)
            // Sin filtro explícito, "toda la cartera" es la del usuario, no la
            // del tenant: un Gestor CAE que no toca el selector no puede acabar
            // con los documentos de los clientes de otro gestor en el informe.
            trabajadorIdsEnAlcance =
                from a in asignacionesContext.Asignaciones
                join c in centrosContext.Centros on a.CentroId equals c.Id
                where a.FechaBaja == null && clienteIdsVisibles.Contains(c.ClienteId)
                select a.TrabajadorId;

        var consultaBase =
            from documento in documentosContext.Documentos.Operativos()
            where documento.TrabajadorId != null
            join trabajador in trabajadoresContext.Trabajadores on documento.TrabajadorId!.Value equals trabajador.Id
            join tipoDocumento in tiposDocumentoContext.TiposDocumento on documento.TipoDocumentoId equals tipoDocumento.Id
            join empresa in empresasContext.Empresas on trabajador.EmpresaId equals empresa.Id into empresasCoincidentes
            from empresa in empresasCoincidentes.DefaultIfEmpty()
            join subcontrata in empresasContext.Empresas on trabajador.SubcontrataId equals subcontrata.Id into subcontratasCoincidentes
            from subcontrata in subcontratasCoincidentes.DefaultIfEmpty()
            select new
            {
                documento.TipoDocumentoId,
                documento.Id,
                documento.TrabajadorId,
                TrabajadorNombre = trabajador.Nombre + " " + trabajador.Apellidos,
                RazonSocial = empresa != null ? empresa.RazonSocial : subcontrata!.RazonSocial,
                TipoDocumentoNombre = tipoDocumento.Nombre,
                documento.EstadoVigencia,
                documento.FechaVencimiento
            };

        if (trabajadorIdsEnAlcance is { } idsEnAlcance)
            consultaBase = consultaBase.Where(f => idsEnAlcance.Contains(f.TrabajadorId!.Value));

        var filas = await consultaBase.ToListAsync(cancellationToken);

        var conEstado = filas
            .Select(f => new FilaReporteDocumentoDto(
                f.Id, f.TrabajadorNombre, f.RazonSocial, f.TipoDocumentoNombre, f.FechaVencimiento,
                CalculadoraEstadoDocumento.Calcular(f.EstadoVigencia, f.FechaVencimiento, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias, parametros.Tolerancia(f.TipoDocumentoId))))
            .Where(f => request.IncluirVigentes || f.Estado is EstadoDocumento.Vencido or EstadoDocumento.Urgente)
            // Vigente y SinCaducidad siguen empatados y se ordenan por fecha.
            .OrderBy(f => SeveridadEstadoDocumento.Rango(
                f.Estado == EstadoDocumento.SinCaducidad ? EstadoDocumento.Vigente : f.Estado))
            .ThenBy(f => f.FechaVencimiento)
            .ToList();

        var alcance = await ResolverTextoAlcanceAsync(request.ClienteId, request.CentroId, cancellationToken);
        return new InformeVigenciaDto(alcance, conEstado);
    }

    private async Task<string> ResolverTextoAlcanceAsync(Guid? clienteId, Guid? centroId, CancellationToken cancellationToken)
    {
        if (centroId is { } cId)
        {
            var centro = await centrosContext.Centros.Where(c => c.Id == cId).Select(c => c.Nombre).SingleOrDefaultAsync(cancellationToken);
            return centro is null ? "Centro" : $"Solo centro: {centro}";
        }

        if (clienteId is { } clId)
        {
            var cliente = await empresasContext.Empresas.Where(c => c.Id == clId).Select(c => c.RazonSocial).SingleOrDefaultAsync(cancellationToken);
            return cliente is null ? "Cliente" : $"{cliente} · todo el Cliente";
        }

        return "Toda la cartera (sin filtrar por Cliente)";
    }
}
