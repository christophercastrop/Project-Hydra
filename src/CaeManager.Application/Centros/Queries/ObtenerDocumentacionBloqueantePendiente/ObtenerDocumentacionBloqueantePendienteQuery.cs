using CaeManager.Application.Empresas;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Centros.Queries.ObtenerDocumentacionBloqueantePendiente;

/// <summary>
/// Mi trabajo: los Trabajadores con Asignación activa a un Centro que hoy NO pueden entrar a ESE Centro porque les falta,
/// o ya no vale con las condiciones de ese Centro, un documento bloqueante (<c>TipoDocumentoCentro.BloqueaAcceso</c>). La
/// regla es única y vive en <see cref="ReglaBloqueoDeAcceso"/>, evaluada POR CENTRO por
/// <see cref="IEvaluacionDeAccesoPorCentroService"/> (decisión del propietario del producto, 2026-10-03, y su corrección de la
/// tarde): un bloqueante ausente y uno vencido bloquean igual, con la vigencia propia y la tolerancia de ese Centro; el
/// sujeto es el Trabajador (documento de Trabajador) o todos los Trabajadores de su Empresa (documento de Empresa), siempre
/// y solo en los Centros que exigen ese documento. Una fila por Trabajador, Centro y requisito. «Bloqueado» es un estado del
/// Trabajador, nunca del Centro. Un Trabajador sin documentación es una fila como cualquier otra (no hay «alta nueva» exenta).
/// Sustituye a ObtenerRequisitosDocumentalesPendientesQuery/RequisitoDocumental (retirados): antes era un check manual a nivel
/// de Centro, ahora es automático y por Trabajador. Un voluntario inactivo (<see cref="IVoluntariosInactivos"/>) no tiene filas
/// propias; si un requisito de Empresa solo afecta en el Centro a voluntarios inactivos, sale una fila de la Empresa, sin
/// Trabajador (decisión del 2026-12-25).
/// </summary>
/// <param name="CentroId">Limita el resultado a ese Centro (el detalle por Trabajador del Centro 360); <c>null</c> = todos los visibles (Mi trabajo).</param>
[AreaDelEncargo("Centros")]
public record ObtenerDocumentacionBloqueantePendienteQuery(Guid? CentroId = null)
    : IRequest<IReadOnlyList<DocumentacionBloqueantePendienteDto>>
{
    /// <summary>En Trabajador 360 se piden juntos los Centros con documentación de la ficha.</summary>
    public Guid? TrabajadorId { get; init; }
    public IReadOnlyCollection<Guid>? CentroIds { get; init; }
}

/// <param name="ClienteId">Cliente del Centro — alimenta la agrupación "por situación" del rediseño de Inicio (hallazgo P-03 de la auditoría de producto 2026-08-16). El Centro ya es exacto aquí, así que no hace falta ningún criterio de desambiguación.</param>
/// <param name="EmpresaId">Empresa del Trabajador (<c>Trabajador.EmpresaId</c>) — sub-agrupación Empresa→Trabajador de "Requiere atención" en vocabulario Consultora (GrupoCola). En una fila de ámbito Empresa es la Empresa dueña del requisito, sea cual sea la columna que la guarde.</param>
/// <param name="TrabajadorId"><c>null</c> (igual que <c>TrabajadorNombre</c>) en la fila de un requisito de Empresa que hoy no
/// tiene a ningún Trabajador activo detrás: quien cuenta Trabajadores bloqueados no la cuenta.</param>
/// <param name="Ambito">Quién es el sujeto del requisito: el Trabajador o su Empresa.</param>
/// <param name="Situacion">Ausente, Vencido, o pendiente en la plataforma del Centro (sin subir o subido sin validar): todos bloquean igual; solo cambia lo que hay que hacer.</param>
/// <param name="ToleranciaDias">Tolerancia que rige en este Centro para el Tipo; con valor mayor que 0, un Vencido es un fin de tolerancia.</param>
/// <param name="VencimientoEfectivo">Cuándo venció en este Centro el documento (con su vigencia propia); <c>null</c> si está ausente.</param>
public record DocumentacionBloqueantePendienteDto(
    Guid CentroId, string CentroNombre, Guid? TrabajadorId, string? TrabajadorNombre,
    Guid TipoDocumentoId, string TipoDocumentoNombre,
    Guid? ClienteId = null, string? ClienteNombre = null,
    Guid? EmpresaId = null, string? EmpresaNombre = null,
    AmbitoAplicacion Ambito = AmbitoAplicacion.Trabajador,
    SituacionDeRequisitoBloqueante Situacion = SituacionDeRequisitoBloqueante.Ausente,
    int ToleranciaDias = 0,
    DateOnly? VencimientoEfectivo = null);

public class ObtenerDocumentacionBloqueantePendienteQueryHandler(
    ICentrosQueryContext centrosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IEmpresasQueryContext empresasContext,
    IVoluntariosInactivos voluntariosInactivos,
    IEvaluacionDeAccesoPorCentroService evaluacionDeAcceso)
    : IRequestHandler<ObtenerDocumentacionBloqueantePendienteQuery, IReadOnlyList<DocumentacionBloqueantePendienteDto>>
{
    public async Task<IReadOnlyList<DocumentacionBloqueantePendienteDto>> Handle(
        ObtenerDocumentacionBloqueantePendienteQuery request, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<Guid>? solicitados = request.CentroId is { } centroSolicitado ? [centroSolicitado] : request.CentroIds;
        if (solicitados is { Count: 0 })
            return [];

        var evaluacion = request.TrabajadorId is { } trabajadorId
            ? await evaluacionDeAcceso.EvaluarTrabajadorAsync(trabajadorId, solicitados ?? [], cancellationToken)
            : await evaluacionDeAcceso.EvaluarAsync(solicitados, cancellationToken);

        var bloqueos = evaluacion.Requisitos
            .Where(r => ReglaBloqueoDeAcceso.Bloquea(r.Resultado.Situacion))
            .ToList();

        if (bloqueos.Count == 0)
            return [];

        var voluntarios = evaluacion.Asignaciones.Where(a => a.EsVoluntario).Select(a => a.TrabajadorId).ToHashSet();
        var inactivos = await voluntariosInactivos.EntreAsync(
            bloqueos.Select(b => b.TrabajadorId).Where(voluntarios.Contains).Distinct().ToList(), cancellationToken);
        // La ficha nunca muestra filas sin Trabajador, ni siquiera si solo quedan voluntarios inactivos.
        if (request.TrabajadorId is { } sujeto)
            bloqueos.RemoveAll(b => b.TrabajadorId != sujeto || inactivos.Contains(b.TrabajadorId));

        // La Empresa sigue debiendo su documento aunque en el Centro solo le queden voluntarios inactivos: esas claves
        // (Centro, Empresa, Tipo) se conservan, sin Trabajador.
        var conTrabajadorActivo = bloqueos
            .Where(b => b.Ambito == AmbitoAplicacion.Empresa && !inactivos.Contains(b.TrabajadorId))
            .Select(b => (b.CentroId, b.EmpresaId, b.TipoDocumentoId))
            .ToHashSet();
        var soloDeLaEmpresa = bloqueos
            .Where(b => b.Ambito == AmbitoAplicacion.Empresa && inactivos.Contains(b.TrabajadorId)
                && !conTrabajadorActivo.Contains((b.CentroId, b.EmpresaId, b.TipoDocumentoId)))
            .DistinctBy(b => (b.CentroId, b.EmpresaId, b.TipoDocumentoId))
            .ToList();
        bloqueos.RemoveAll(b => inactivos.Contains(b.TrabajadorId));

        if (bloqueos.Count == 0 && soloDeLaEmpresa.Count == 0)
            return [];

        var filasDeSalida = bloqueos.Select(b => (Requisito: b, SinTrabajador: false))
            .Concat(soloDeLaEmpresa.Select(b => (Requisito: b, SinTrabajador: true)))
            .ToList();
        var centroIds = filasDeSalida.Select(f => f.Requisito.CentroId).Distinct().ToList();
        var tipoIds = filasDeSalida.Select(f => f.Requisito.TipoDocumentoId).Distinct().ToList();

        var centros = await NombreYClienteDeCentros.LeerAsync(centrosContext, empresasContext, centroIds, cancellationToken);

        var tipos = await tiposDocumentoContext.TiposDocumento
            .Where(t => tipoIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Nombre })
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        var trabajadores = evaluacion.Asignaciones
            .GroupBy(a => a.TrabajadorId)
            .ToDictionary(g => g.Key, g => g.First());

        var empresaIdsParaNombre = filasDeSalida
            .Select(f => f.Requisito.EmpresaId ?? trabajadores[f.Requisito.TrabajadorId].EmpresaPropiaId)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
        var nombresPorEmpresa = empresaIdsParaNombre.Count == 0
            ? new Dictionary<Guid, string>()
            : await empresasContext.Empresas
                .Where(e => empresaIdsParaNombre.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);

        var pendientes = new List<DocumentacionBloqueantePendienteDto>();
        foreach (var (bloqueo, sinTrabajador) in filasDeSalida)
        {
            if (!centros.TryGetValue(bloqueo.CentroId, out var centro)) continue;
            if (!tipos.TryGetValue(bloqueo.TipoDocumentoId, out var tipoNombre)) continue;

            var trabajador = trabajadores[bloqueo.TrabajadorId];
            var empresaId = bloqueo.EmpresaId ?? trabajador.EmpresaPropiaId;
            var empresaNombre = empresaId is { } id && nombresPorEmpresa.TryGetValue(id, out var nombreEmpresa)
                ? nombreEmpresa
                : null;

            pendientes.Add(new DocumentacionBloqueantePendienteDto(
                bloqueo.CentroId, centro.Nombre,
                sinTrabajador ? null : bloqueo.TrabajadorId, sinTrabajador ? null : trabajador.TrabajadorNombre,
                bloqueo.TipoDocumentoId, tipoNombre,
                ClienteId: centro.ClienteId, ClienteNombre: centro.ClienteNombre,
                EmpresaId: empresaId, EmpresaNombre: empresaNombre,
                Ambito: bloqueo.Ambito, Situacion: bloqueo.Resultado.Situacion,
                ToleranciaDias: bloqueo.ToleranciaDias, VencimientoEfectivo: bloqueo.Resultado.VencimientoEfectivo));
        }

        return pendientes.OrderBy(p => p.CentroNombre).ThenBy(p => p.TrabajadorNombre).ToList();
    }
}
