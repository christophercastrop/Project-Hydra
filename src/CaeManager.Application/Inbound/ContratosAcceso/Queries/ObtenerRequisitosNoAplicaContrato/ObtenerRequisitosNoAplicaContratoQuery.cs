using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;

/// <summary>
/// Los requisitos de un contrato de acceso del Tenant TCE con su «No aplica» vigente (B-11): lo que necesita el diálogo de
/// «No aplica» (tarjetas 3 y 11, DL 2026-11-25) para marcar con <c>MarcarNoAplicaRequisitoCommand</c> y editar o retirar con
/// <c>EditarNoAplicaRequisitoCommand</c>. Nula si no existe o quien lee no lo ve, igual que si no existiera.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerRequisitosNoAplicaContratoQuery(Guid ContratoAccesoId) : IRequest<RequisitosNoAplicaContratoDto?>;

/// <summary>
/// <para>
/// <b>Autoridad.</b> La capacidad de leer Inbound, el contrato visible por su Cliente empresarial
/// (<see cref="ContratoAccesoAutorizacion"/>, como <c>ObtenerContratoAccesoPorIdQuery</c>) y el lado de gestión del Tenant TCE
/// (<see cref="PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync"/>, como las lecturas de plantillas): un usuario de portal
/// recibe nulo. Todo es del Tenant TCE de la sesión; el filtro global de Tenant y la RLS acotan las filas y nada cruza Tenants.
/// </para>
/// <para>
/// <b>Universo.</b> Los requisitos sobre los que Marcar admite un «No aplica» (<see cref="RequisitosNoAplicaDelContrato"/>): los
/// activos de una plantilla visible que alcanza al contrato, de cualquier Entidad y nivel; los N1 salen con
/// <see cref="RequisitoNoAplicaContratoDto.AdmiteNoAplica"/> falso. No es la resolución por capas de la aptitud: no mira el país
/// ni el modelo de contratación, ni añade los niveles de un ajuste «Incluir», que no admiten «No aplica». Un «No aplica» vigente
/// de un requisito que ya no está en el universo (plantilla retirada o fuera de cartera, Actividad anulada) no sale.
/// </para>
/// </summary>
public class ObtenerRequisitosNoAplicaContratoQueryHandler(
    IContratosAccesoQueryContext contratosContext, IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext, IAlcanceDatosService alcanceDatos, TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound, IDocumentosQueryContext documentosContext)
    : IRequestHandler<ObtenerRequisitosNoAplicaContratoQuery, RequisitosNoAplicaContratoDto?>
{
    public async Task<RequisitosNoAplicaContratoDto?> Handle(
        ObtenerRequisitosNoAplicaContratoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken))
            return null;

        var contrato = await contratosContext.ContratosAcceso.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
            return null;

        if (await RequisitosNoAplicaDelContrato.PlantillasAsync(
                contrato, alcanceDatos, plantillasContext, contratosContext, cancellationToken) is not { } alcanzan)
            return null;

        var capas = await alcanzan.Select(p => new { p.Id, p.Tipo }).ToDictionaryAsync(p => p.Id, p => p.Tipo, cancellationToken);
        // Dos lecturas: una plantilla retirada entre las dos deja sus requisitos sin capa, y no salen.
        var requisitos = (await RequisitosNoAplicaDelContrato.Requisitos(alcanzan, plantillasContext).ToListAsync(cancellationToken))
            .Where(r => capas.ContainsKey(r.PlantillaId))
            .ToList();

        var tipoIds = requisitos.Select(r => r.TipoDocumentoId).Distinct().ToList();
        var nombres = tipoIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await tiposContext.TiposDocumento.AsNoTracking()
                .Where(t => tipoIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        // Vigente hoy con la misma regla que Marcar (Q12) y la resolución por capas: el día de negocio de Europe/Madrid.
        var hoy = DiaDeNegocio.Hoy(reloj);
        var requisitoIds = requisitos.Select(r => r.Id).ToList();
        var vigentes = requisitoIds.Count == 0
            ? []
            : (await plantillasContext.ExcepcionesRequisito.AsNoTracking()
                    .Where(e => e.ContratoAccesoId == contrato.Id && requisitoIds.Contains(e.RequisitoId))
                    .ToListAsync(cancellationToken))
                .Where(e => e.EstaVigente(hoy))
                .ToList();
        // El tipo de cada respaldo registrado, por Id: el Documento pudo sustituirse después y sigue siendo el que se registró.
        var respaldoIds = vigentes.Select(e => e.DocumentoRespaldoId).Distinct().ToList();
        var tipoDeRespaldo = respaldoIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await documentosContext.Documentos.AsNoTracking()
                .Where(d => respaldoIds.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id, d => d.TipoDocumentoId, cancellationToken);
        var tiposDeRespaldo = tipoDeRespaldo.Values.Where(t => !nombres.ContainsKey(t)).Distinct().ToList();
        if (tiposDeRespaldo.Count > 0)
            foreach (var (id, nombre) in await tiposContext.TiposDocumento.AsNoTracking()
                         .Where(t => tiposDeRespaldo.Contains(t.Id))
                         .Select(t => new { t.Id, t.Nombre })
                         .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken))
                nombres[id] = nombre;
        string? TipoDelRespaldo(Guid documentoId) =>
            tipoDeRespaldo.TryGetValue(documentoId, out var tipoId) ? nombres.GetValueOrDefault(tipoId) : null;

        // El de todo el contrato primero; después, los de un sujeto concreto.
        var porRequisito = vigentes
            .OrderBy(e => e.SujetoId is not null).ThenBy(e => e.SujetoId).ThenBy(e => e.Id)
            .Select(e => (e.RequisitoId, NoAplica: new NoAplicaVigenteDto(
                e.Id, e.Version, e.SujetoId, e.Motivo, e.AutorizadoPorNombre, e.AutorizadoPorCargo, e.DocumentoRespaldoId,
                e.VigenteDesde, e.VigenteHasta, TipoDelRespaldo(e.DocumentoRespaldoId))))
            .ToLookup(x => x.RequisitoId, x => x.NoAplica);

        var filas = requisitos
            .Select(r => new RequisitoNoAplicaContratoDto(
                r.Id, r.PlantillaId, capas[r.PlantillaId], r.TipoDocumentoId,
                nombres.GetValueOrDefault(r.TipoDocumentoId) ?? "Requisito sin nombre", r.Entidad, r.Origen, r.NivelOrigen,
                r.BloqueaAcceso, AdmiteNoAplica: r.NivelOrigen != NivelExigencia.N1, porRequisito[r.Id].ToList()))
            .OrderBy(f => f.Entidad).ThenBy(f => f.TipoDocumentoNombre, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(f => f.Capa).ThenBy(f => f.RequisitoId)
            .ToList();

        var cerrado = contrato.EstadoEfectivo is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado
            or EstadoContratoAcceso.Rechazado;
        return new RequisitosNoAplicaContratoDto(contrato.Id, cerrado, hoy, filas);
    }
}
