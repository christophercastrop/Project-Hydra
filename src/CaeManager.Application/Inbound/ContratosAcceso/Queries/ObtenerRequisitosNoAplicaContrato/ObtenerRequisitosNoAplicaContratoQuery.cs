using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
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
/// <see cref="RequisitoNoAplicaContratoDto.AdmiteNoAplica"/> falso. El país y la vigencia de la Actividad limitan la resolución
/// de hoy, pero se conservan las filas para ajustes. Los niveles de «Incluir» no admiten «No aplica». Un «No aplica» vigente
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

        var capas = await alcanzan.Select(p => new { p.Id, p.Tipo, p.ActividadId }).ToDictionaryAsync(p => p.Id, cancellationToken);
        // Dos lecturas: una plantilla retirada entre las dos deja sus requisitos sin capa, y no salen.
        var requisitos = (await RequisitosNoAplicaDelContrato.Requisitos(alcanzan, plantillasContext)
            .AsNoTracking().ToListAsync(cancellationToken))
            .Where(r => capas.ContainsKey(r.PlantillaId))
            .Select(r => r.HistorialEdiciones.ParaContrato(r, contrato.OrdenAltaRequisitos))
            .ToList();

        // Vigente hoy con la misma regla que Marcar (Q12) y la resolución por capas: el día de negocio de Europe/Madrid.
        var hoy = DiaDeNegocio.Hoy(reloj);
        var requisitoIds = requisitos.Select(r => r.Id).ToList();
        var ajustes = await plantillasContext.AjustesRequisitoContrato.AsNoTracking()
            .Where(a => a.ContratoAccesoId == contrato.Id && a.AnuladoEnUtc == null
                && (a.VigenteHasta == null || a.VigenteHasta >= hoy)
                && (a.Clase == ClaseAjusteRequisito.Incluir || (a.RequisitoId != null && requisitoIds.Contains(a.RequisitoId.Value))))
            .OrderBy(a => a.VigenteDesde).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);
        var tipoIds = requisitos.Select(r => r.TipoDocumentoId)
            .Concat(ajustes.Where(a => a.TipoDocumentoId != null).Select(a => a.TipoDocumentoId!.Value)).Distinct().ToList();
        var tipos = await tiposContext.TiposDocumento.AsNoTracking()
            .Where(t => tipoIds.Contains(t.Id)).ToListAsync(cancellationToken);
        var nombres = tipos.ToDictionary(t => t.Id, t => t.Nombre);
        var archivados = tipos.Where(t => t.Archivado).Select(t => t.Id).ToHashSet();
        var conTolerancia = tipos.Where(ReglaToleranciaRequisito.AdmiteTolerancia).Select(t => t.Id).ToHashSet();
        string Nombre(Guid tipoId) => nombres.GetValueOrDefault(tipoId) ?? "Requisito sin nombre";
        var modificaciones = ajustes.Where(a => a.RequisitoId != null)
            .ToLookup(a => a.RequisitoId!.Value, a => new AjusteContratoDto(
                a.Id, a.Version, a.VigenteDesde, a.VigenteHasta, a.Motivo,
                new ValoresModificadosRequisito(a.ModoVigencia, a.VigenciaMeses, a.ToleranciaDias, a.BloqueaAcceso), null));
        var vigentes = requisitoIds.Count == 0
            ? []
            : (await plantillasContext.ExcepcionesRequisito.AsNoTracking()
                    .Where(e => e.ContratoAccesoId == contrato.Id && requisitoIds.Contains(e.RequisitoId))
                    .ToListAsync(cancellationToken))
                .Where(e => e.EstaVigente(hoy))
                .ToList();
        // El tipo de cada respaldo registrado, por Id: el Documento pudo sustituirse después y sigue siendo el que se registró.
        var respaldoIds = vigentes.Select(e => e.DocumentoRespaldoId).OfType<Guid>().Distinct().ToList();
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
        string? TipoDelRespaldo(Guid? respaldo) =>
            respaldo is { } documentoId && tipoDeRespaldo.TryGetValue(documentoId, out var tipoId) ? nombres.GetValueOrDefault(tipoId) : null;

        // El de todo el contrato primero; después, los de un sujeto concreto.
        var porRequisito = vigentes
            .OrderBy(e => e.SujetoId is not null).ThenBy(e => e.SujetoId).ThenBy(e => e.Id)
            .Select(e => (e.RequisitoId, NoAplica: new NoAplicaVigenteDto(
                e.Id, e.Version, e.SujetoId, e.Motivo, e.AutorizadoPorNombre, e.AutorizadoPorCargo, e.DocumentoRespaldoId,
                e.VigenteDesde, e.VigenteHasta, TipoDelRespaldo(e.DocumentoRespaldoId))))
            .ToLookup(x => x.RequisitoId, x => x.NoAplica);

        var actividadesHoy = new HashSet<Guid>();
        if (!(contrato.FechaFin < hoy || contrato.FechaCierreReal < hoy) && capas.Values.Any(p => p.ActividadId.HasValue))
        {
            var actividades = await contratosContext.ActividadesContrato.AsNoTracking()
                .Where(a => a.ContratoAccesoId == contrato.Id).ToListAsync(cancellationToken);
            foreach (var actividad in actividades)
                if (ValoradorRequisitoInbound.ActividadCuentaEn(actividad, contrato, hoy, ignorarInicioDelContrato: false))
                    actividadesHoy.Add(actividad.ActividadId);
        }
        bool CuentaHoy(Guid plantillaId) =>
            capas[plantillaId].ActividadId is not { } id || actividadesHoy.Contains(id);

        // Las equivalencias solo cambian qué documentos acreditan un nivel. Aquí se muestran sus condiciones, no la aptitud.
        var todas = requisitos.Select(r => new RequisitoEnCapa(r, capas[r.PlantillaId].Tipo)).ToList();
        // Aislar el filtro de país sin aplicar vigencias de Actividad, excepciones ni ajustes.
        var porPais = ResolucionRequisitosPorCapas.Resolver(todas, contrato.Id, contrato.PaisEmpresaContratista,
            [], [], [], EntidadRequisito.Empresa, null, null, hoy)
            .SelectMany(t => t.Niveles).Select(n => n.Requisito!.Id).ToHashSet();
        var enCapa = todas.Where(c => CuentaHoy(c.Requisito.PlantillaId)).ToList();
        var niveles = new Dictionary<Guid, NivelContratoDto>();
        var incluidos = new Dictionary<Guid, NivelContratoDto>();
        // Depende solo del ámbito efectivo del lector, nunca de si hay otras plantillas en este contrato.
        var mostrarConjunto = await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken);
        var efectivos = Enum.GetValues<EntidadRequisito>().SelectMany(entidad =>
            ResolucionRequisitosPorCapas.Resolver(
                enCapa, contrato.Id, contrato.PaisEmpresaContratista, vigentes, [], ajustes, entidad, null, null, hoy));
        foreach (var tipo in efectivos)
        {
            foreach (var nivel in tipo.Niveles)
            {
                var efectivo = new NivelContratoDto(nivel.Vigencias, conTolerancia.Contains(tipo.TipoDocumentoId) ? nivel.ToleranciaDias : 0,
                    nivel.BloqueaAcceso, mostrarConjunto ? tipo.CubreNiveles : null, mostrarConjunto ? tipo.BloqueaAcceso : null);
                if (nivel.Requisito is { } requisito) niveles[requisito.Id] = efectivo;
                else incluidos[tipo.TipoDocumentoId] = efectivo;
            }
        }

        // Solo una inclusión por tipo puede estar en vigor en un mismo día. Las futuras conservan sus propios valores.
        var inclusiones = ajustes.Where(a => a.Clase == ClaseAjusteRequisito.Incluir)
            .Select(a =>
            {
                var tipoId = a.TipoDocumentoId!.Value;
                var atributos = new AtributosInclusionRequisito(a.ModoVigencia!.Value, a.VigenciaMeses, a.ToleranciaDias, a.BloqueaAcceso!.Value,
                    a.TiposContratacion!.Value, a.BloqueaPago!.Value, a.Criterio, a.AmbitoDocumento!.Value);
                var ajuste = new AjusteContratoDto(a.Id, a.Version, a.VigenteDesde, a.VigenteHasta, a.Motivo, null, atributos);
                return new InclusionContratoDto(tipoId, Nombre(tipoId), a.Entidad!.Value, ajuste)
                {
                    TipoArchivado = archivados.Contains(tipoId),
                    AdmiteTolerancia = conTolerancia.Contains(tipoId),
                    NivelHoy = a.EstaVigente(hoy) ? incluidos.GetValueOrDefault(tipoId) : null,
                };
            }).ToList();
        var filas = requisitos
            .Select(r => new RequisitoNoAplicaContratoDto(
                r.Id, r.PlantillaId, capas[r.PlantillaId].Tipo, r.TipoDocumentoId,
                Nombre(r.TipoDocumentoId), r.Entidad, r.TiposContratacion, r.Origen, r.NivelOrigen,
                r.BloqueaAcceso, AdmiteNoAplica: r.NivelOrigen != NivelExigencia.N1, porRequisito[r.Id].ToList())
            {
                ActividadId = capas[r.PlantillaId].ActividadId,
                ActividadFueraDeVigencia = !CuentaHoy(r.PlantillaId),
                Ajustes = modificaciones[r.Id].ToList(),
                NivelHoy = niveles.GetValueOrDefault(r.Id),
                ExcluidoPorPais = r.Entidad == EntidadRequisito.Empresa && !porPais.Contains(r.Id),
                ModoPlantilla = r.ModoVigencia,
                MesesPlantilla = r.VigenciaMeses,
                ToleranciaPlantilla = r.ToleranciaDias,
                AdmiteTolerancia = conTolerancia.Contains(r.TipoDocumentoId),
            })
            .OrderBy(f => f.Entidad).ThenBy(f => f.TipoDocumentoNombre, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(f => f.Capa).ThenBy(f => f.RequisitoId)
            .ToList();

        var cerrado = contrato.EstadoEfectivo is EstadoContratoAcceso.Finalizado or EstadoContratoAcceso.Cancelado
            or EstadoContratoAcceso.Rechazado;
        return new RequisitosNoAplicaContratoDto(contrato.Id, cerrado, hoy, filas)
        {
            FechaInicio = contrato.FechaInicio,
            FechaFin = contrato.FechaFin,
            Inclusiones = inclusiones,
        };
    }
}
