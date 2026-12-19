using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerPreviaEdicionGeneralQuery(Guid PlantillaId, Guid RequisitoId, Guid Version,
    AtributosRequisito Atributos) : IRequest<PreviaEdicionGeneralDto?>;

public sealed record PreviaEdicionGeneralDto(int Contratos, int OriginalesEnContratos, DateOnly Dia, string Confirmacion);

/// <summary>La previa se calcula con el criterio propuesto. Solo se puede confirmar el conjunto completo.</summary>
public sealed class ObtenerPreviaEdicionGeneralQueryHandler(
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos,
    IAlcanceDatosService alcanceDatos, IAutorizacionInbound autorizacionInbound, ISender mediador, TimeProvider reloj,
    IInvalidadorAlcance invalidador, ICurrentUserService usuario, IActorAuditoria actor, ITenantActual tenant,
    ICatalogoBaseQueryContext catalogo, IVeredictosInboundQueryContext veredictos, ILectorDocumentosInbound lector)
    : IRequestHandler<ObtenerPreviaEdicionGeneralQuery, PreviaEdicionGeneralDto?>
{
    internal sealed record Original(ParticipacionContratoAcceso Participacion, EvidenciaInbound Evidencia,
        TipoDocumento Tipo, NivelExigido Nivel, DocumentoInboundDto? Sustituto = null);

    internal sealed record Plan(PreviaEdicionGeneralDto Previa, Guid UsuarioId, Guid TenantId,
        Guid[] Contratos, List<Original> Originales);

    public async Task<PreviaEdicionGeneralDto?> Handle(ObtenerPreviaEdicionGeneralQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || contratos.HayTransaccionAbierta)
            return null;
        return (await PrepararAsync(request, cancellationToken))?.Previa;
    }

    internal async Task<Plan?> PrepararAsync(ObtenerPreviaEdicionGeneralQuery request, CancellationToken ct)
    {
        if (contratos.HayTransaccionAbierta)
            return null;
        var plan = await CalcularAsync(request, ct);
        if (plan is null)
            return null;

        // X-1 debe dejar su traza incluso si el guardado posterior se revierte.
        var sustitutos = new Dictionary<Guid, DocumentoInboundDto>();
        if (plan.Originales.Count > 0)
        {
            var ids = plan.Originales.Select(o => o.Evidencia.ContratoAccesoId).Distinct().ToArray();
            var docs = await lector.DocumentosAutorizadosAsync(ids, conCadenaCompleta: true, ct);
            var activos = await CatalogoValidacionInbound.LeerAsync(tipos, ct);
            foreach (var grupo in plan.Originales.GroupBy(o => o.Evidencia.ContratoAccesoId))
            {
                if (!docs.TryGetValue(grupo.Key, out var lista))
                    return null;
                var porId = lista.Where(d => d.EvidenciaAnteriorId is null).ToLookup(d => d.DocumentoId);
                var porEvidencia = lista.Where(d => d.EvidenciaAnteriorId.HasValue).ToLookup(d => d.EvidenciaAnteriorId!.Value);
                foreach (var original in grupo)
                {
                    var e = original.Evidencia;
                    if (!porId.Contains(e.DocumentoOrigenId)
                        && porEvidencia[e.Id].ToArray() is [var nuevo]
                        && !nuevo.SoloConclusionAptitud && nuevo.TrabajadorId == e.TrabajadorOrigenId
                        // El corte del relevo es la sustitución explícita del original aceptado, y lo aplica la base.
                        && activos.Resolver(nuevo) is { RevelaSalud: false, SoloConclusionAptitud: false } sucesor
                        && sucesor.Id == e.TipoDocumentoId)
                    {
                        sustitutos[e.Id] = nuevo;
                        continue;
                    }
                    if (porId[e.DocumentoOrigenId].ToArray() is not [var visible] || visible.SoloConclusionAptitud
                        || visible.TrabajadorId != e.TrabajadorOrigenId || visible.SubidoUtc != e.SubidoEnUtc
                        || visible.FechaEmision != e.FechaEmision || visible.FechaVencimiento != e.FechaVencimiento
                        || activos.Resolver(visible) is not { RevelaSalud: false, SoloConclusionAptitud: false } tipo
                        || tipo.Id != e.TipoDocumentoId)
                        return null;
                }
            }
        }

        var segunda = await CalcularAsync(request, ct);
        if (segunda is null || segunda.Previa != plan.Previa)
            return null;
        return segunda with
        {
            Originales = segunda.Originales.Select(o => o with { Sustituto = sustitutos.GetValueOrDefault(o.Evidencia.Id) }).ToList()
        };
    }

    internal async Task<Plan?> CalcularAsync(ObtenerPreviaEdicionGeneralQuery request, CancellationToken ct)
    {
        invalidador.Invalidar();
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;
        var identidad = await actor.ObtenerAsync();
        if (identidad.ResolverTipoActor() != TipoActor.Persona || identidad.ActorRealUsuarioId != id
            || identidad.UsuarioSimuladoId.HasValue || identidad.Via is TipoViaAcceso.SesionPrivilegiada or TipoViaAcceso.Desconocida)
            return null;

        var filtro = await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcanceDatos, ct);
        if (filtro is null || request.Version == Guid.Empty || request.Atributos is null
            || !(await new AtributosRequisitoValidator().ValidateAsync(request.Atributos, ct)).IsValid)
            return null;
        var consulta = PlantillaRequisitosAutorizacion.AplicarA(plantillas.PlantillasRequisitos.AsNoTracking(), filtro)
            .Where(p => p.Id == request.PlantillaId && p.Activa && p.Version == request.Version
                && p.Tipo != TipoPlantillaRequisitos.PorPuesto);
        var plantilla = await consulta.Include(p => p.Requisitos).SingleOrDefaultAsync(ct);
        if (plantilla is null || !await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(plantilla, alcanceDatos, ct)
            || plantilla.Requisitos.SingleOrDefault(r => r.Id == request.RequisitoId && r.Activo) is not { } propuesto
            || propuesto.Entidad == EntidadRequisito.VehiculoOMaquina)
            return null;
        var tipo = await tipos.TiposDocumento.AsNoTracking().SingleOrDefaultAsync(t => t.Id == propuesto.TipoDocumentoId, ct);
        if (tipo is not { Archivado: false, RevelaSalud: false, SoloConclusionAptitud: false })
            return null;
        var baseAdoptada = propuesto.RequisitoBaseId is { } baseId
            ? await catalogo.CatalogoRequisitosBase.AsNoTracking().SingleOrDefaultAsync(b => b.Id == baseId, ct) : null;
        if (propuesto.RequisitoBaseId.HasValue && baseAdoptada is null)
            return null;
        try
        {
            // Solo la copia sin seguimiento. La versión que importa es la de la plantilla persistida.
            if (!plantilla.EditarRequisitoTambienParaExistentes(propuesto.Id, tipo, baseAdoptada, request.Atributos))
                return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return null;
        }

        var corte = reloj.GetUtcNow().UtcDateTime;
        var hoy = DiaDeNegocio.De(corte);
        var universo = Afectados(plantilla, hoy);
        var legibles = await LecturaInboundAutoridad.LegiblesAsync(universo, alcanceDatos, usuario, ct);
        var centros = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(ct);
        if (centros is not null)
            legibles = legibles.Where(c => centros.Contains(c.CentroId));
        var filas = await legibles.AsNoTracking().Include(c => c.Participaciones).OrderBy(c => c.Id).ToListAsync(ct);
        var ids = filas.Select(c => c.Id).ToArray();
        var equivalentes = await plantillas.EquivalenciasDocumentales
            .Where(e => e.RequisitoId == propuesto.Id && e.Activa).Select(e => e.TipoDocumentoId).ToListAsync(ct);
        if (await universo.AnyAsync(c => !ids.Contains(c.Id), ct)
            || await veredictos.VeredictosInbound.AnyAsync(v => ids.Contains(v.ContratoAccesoId)
                && v.Estado == EstadoVeredictoInbound.EnVentana
                && (v.TipoDocumentoId == tipo.Id || equivalentes.Contains(v.TipoDocumentoId)), ct))
            return null;
        var originales = await CandidatosAsync(filas, propuesto, equivalentes.Append(tipo.Id).ToHashSet(), corte, ct);
        if (originales is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != id
            || await actor.ObtenerAsync() != identidad || DiaDeNegocio.Hoy(reloj) != hoy || !await consulta.AnyAsync(ct))
            return null;

        var huella = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Formato = 1,
            propietario,
            id,
            hoy,
            request.Version,
            Criterio = RevisionRequisito.AntesDeEditar(propuesto, 0, true),
            Contratos = filas.Select(c => new { c.Id, c.Version }),
            Originales = originales.Select(o => new
            {
                o.Participacion.Id,
                EvidenciaId = o.Evidencia.Id,
                o.Evidencia.Version,
                o.Nivel.Vigencias,
                o.Nivel.ToleranciaDias,
                o.Nivel.BloqueaAcceso,
                o.Nivel.BloqueaPago
            })
        }));
        return new(new(ids.Length, originales.Count, hoy, Convert.ToHexStringLower(huella)), id, propietario, ids, originales);
    }

    private IQueryable<ContratoAcceso> Afectados(PlantillaRequisitos plantilla, DateOnly hoy)
    {
        // Vencer no equivale a cerrar. Una ampliación de vigencia puede recuperar las evidencias.
        // CandidatosAsync impide aplicar la edición si un original reutilizable no se puede cotejar hoy.
        var abiertos = contratos.ContratosAcceso.Where(c => c.Estado != EstadoContratoAcceso.Cancelado
            && c.Estado != EstadoContratoAcceso.Rechazado && (c.FechaCierreReal == null || c.FechaCierreReal >= hoy)
            && (c.FechaFin == null || c.FechaFin >= hoy
                || c.FechaCierreReal == null && (c.Estado == EstadoContratoAcceso.Activo || c.Estado == EstadoContratoAcceso.Suspendido)));
        return plantilla.Tipo switch
        {
            TipoPlantillaRequisitos.DeCentro => abiertos.Where(c => c.CentroId == plantilla.CentroId),
            TipoPlantillaRequisitos.ExigenciasClienteEmpresarial => abiertos.Where(c => c.ClienteEmpresarialId == plantilla.ClienteEmpresarialId),
            TipoPlantillaRequisitos.PorActividad => abiertos.Where(c => contratos.ActividadesContrato.Any(a =>
                a.ContratoAccesoId == c.Id && a.ActividadId == plantilla.ActividadId
                && !(a.CerradaEnUtc != null && a.VigenteHasta == null) && (a.VigenteHasta == null || a.VigenteHasta >= hoy))),
            TipoPlantillaRequisitos.PorRiesgo => abiertos.Where(c => contratos.RiesgosContrato.Any(r =>
                r.ContratoAccesoId == c.Id && r.Validado && r.RiesgoId == plantilla.RiesgoId)),
            _ => throw new InvalidOperationException("La plantilla no admite una edición general.")
        };
    }

    private async Task<List<Original>?> CandidatosAsync(List<ContratoAcceso> filas, RequisitoPlantilla propuesto,
        IReadOnlySet<Guid> tiposPosibles, DateTime corte, CancellationToken ct)
    {
        if (filas.Count == 0)
            return [];

        var hoy = DiaDeNegocio.De(corte);
        var ids = filas.Select(c => c.Id).ToArray();
        var definiciones = await ValoradorRequisitoInbound.PrepararExigenciasAsync(contratos, plantillas, tipos, null,
            filas, hoy, false, ct, soloDefinicion: true, propuestaGeneral: propuesto);
        var exigencias = definiciones(hoy);
        var porContrato = (await evidencias.EvidenciasInbound.AsNoTracking()
            .Where(e => ids.Contains(e.ContratoAccesoId) && (e.Estado == EstadoEvidenciaInbound.Aceptada || e.SoloConclusionAptitud))
            .OrderBy(e => e.Id).ToListAsync(ct)).ToLookup(e => e.ContratoAccesoId);
        List<Original> resultado = [];
        foreach (var contrato in filas)
        {
            ct.ThrowIfCancellationRequested();
            var grupos = porContrato[contrato.Id].GroupBy(e => (e.TenantOrigenId, e.TrabajadorOrigenId));
            foreach (var sujeto in grupos)
            {
                var (origen, trabajador) = sujeto.Key;
                var entidad = trabajador is null ? EntidadRequisito.Empresa : EntidadRequisito.Trabajador;
                if (entidad != propuesto.Entidad)
                    continue;
                var nivel = exigencias.Pedidos(contrato.Id, contrato.PaisEmpresaContratista, entidad, trabajador)
                    .SelectMany(p => p.Niveles).SingleOrDefault(n => n.Requisito?.Id == propuesto.Id);
                var participacion = contrato.ParticipacionVigenteDe(origen, hoy);
                if (nivel is null)
                {
                    // Un «No aplica» temporal o una Actividad futura pueden volver a exigir este nivel.
                    // Nunca dejar que la nueva revisión recupere un original sin revalidación.
                    if (sujeto.Any(e => e.Estado == EstadoEvidenciaInbound.Aceptada && tiposPosibles.Contains(e.TipoDocumentoId)
                        && (participacion is null || participacion.AdmiteSubida(e.SubidoEnUtc))))
                        return null;
                    continue;
                }
                foreach (var e in sujeto.Where(e => nivel.TiposQueLoCubren.Contains(e.TipoDocumentoId)
                    && e.Estado == EstadoEvidenciaInbound.Aceptada))
                {
                    // Un reingreso con conservación podría reutilizar el original sin la decisión de la nueva revisión.
                    if (participacion is null || !participacion.EstaActiva)
                        return null;
                    if (!participacion.AdmiteSubida(e.SubidoEnUtc))
                        continue;
                    if (origen != contrato.TenantContratistaId || !contrato.VigenteEn(hoy) || e.ValidadaEnUtc > corte
                        || e.SubidoEnUtc is null || e.SubidoEnUtc > e.ValidadaEnUtc || e.HuellaSha256 is null
                        || exigencias.ReservadoEnPrevia(nivel, sujeto)
                        || exigencias.Tipo(e.TipoDocumentoId) is not { Archivado: false, RevelaSalud: false, SoloConclusionAptitud: false } tipo)
                        return null;
                    resultado.Add(new(participacion, e, tipo, nivel));
                }
            }
        }
        return resultado.OrderBy(o => o.Evidencia.ContratoAccesoId).ThenBy(o => o.Evidencia.Id).ToList();
    }
}
