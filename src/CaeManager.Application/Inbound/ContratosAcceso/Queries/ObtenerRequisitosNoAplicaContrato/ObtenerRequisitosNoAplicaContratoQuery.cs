using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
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
/// <see cref="RequisitoNoAplicaContratoDto.AdmiteNoAplica"/> falso. La resolución de hoy y los ajustes se muestran sin filtrar
/// estas filas por país ni añadirles los niveles de «Incluir», que no admiten «No aplica». El de una Actividad que hoy no cuenta en el
/// contrato (aún no ha empezado o ya acabó) también sale, sin nivel de hoy y con <see cref="RequisitoNoAplicaContratoDto.SinActividadHoy"/>. Un «No aplica» vigente
/// de un requisito que ya no está en el universo (plantilla retirada o fuera de cartera, Actividad anulada) no sale.
/// </para>
/// </summary>
public class ObtenerRequisitosNoAplicaContratoQueryHandler(
    IContratosAccesoQueryContext contratosContext, IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext, IAlcanceDatosService alcanceDatos, TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound, IDocumentosQueryContext documentosContext, ICatalogoBaseQueryContext catalogo)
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

        var plantillas = await alcanzan.Select(p => new { p.Id, p.Tipo, p.ActividadId, p.RiesgoId }).ToListAsync(cancellationToken);
        var capas = plantillas.ToDictionary(p => p.Id, p => p.Tipo);
        var actividadIds = plantillas.Select(p => p.ActividadId).OfType<Guid>().ToList();
        var riesgoIds = plantillas.Select(p => p.RiesgoId).OfType<Guid>().ToList();
        var riesgos = riesgoIds.Count == 0 ? [] : await catalogo.CatalogoRiesgos
            .Where(r => riesgoIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Nombre, cancellationToken);
        var actividadPorPlantilla = plantillas.ToDictionary(p => p.Id, p => p.ActividadId);
        // Dos lecturas: una plantilla retirada entre las dos deja sus requisitos sin capa, y no salen.
        var requisitos = (await RequisitosNoAplicaDelContrato.Requisitos(alcanzan, plantillasContext)
            .AsNoTracking().ToListAsync(cancellationToken))
            .Where(r => capas.ContainsKey(r.PlantillaId))
            .Select(r => r.HistorialEdiciones.ParaContrato(r, contrato.OrdenAltaRequisitos))
            .ToList();

        // Vigente hoy con la misma regla que Marcar (Q12) y la resolución por capas: el día de negocio de Europe/Madrid.
        var hoy = DiaDeNegocio.Hoy(reloj);
        // La regla de la aptitud con el contrato ya empezado. En uno que aún no ha empezado se mira en su primer día, como el
        // simulador: si no, todas sus Actividades dirían que hoy no se exigen junto a filas del Centro que dicen que sí.
        var actividadesHoy = (await contratosContext.ActividadesContrato.AsNoTracking()
                .Where(a => a.ContratoAccesoId == contrato.Id).ToListAsync(cancellationToken))
            .Where(a => !(contrato.FechaFin < hoy || contrato.FechaCierreReal < hoy)
                && ValoradorRequisitoInbound.ActividadCuentaEn(a, contrato, hoy, ignorarInicioDelContrato: true))
            .Select(a => a.ActividadId).ToHashSet();
        var sinActividadHoy = plantillas
            .Where(p => p.Tipo == TipoPlantillaRequisitos.PorActividad && !(p.ActividadId is { } a && actividadesHoy.Contains(a)))
            .Select(p => p.Id).ToHashSet();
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

        // Las equivalencias solo cambian qué documentos acreditan un nivel. Aquí se muestran sus condiciones, no la aptitud.
        var enCapa = requisitos.Where(r => !sinActividadHoy.Contains(r.PlantillaId)).Select(r => new RequisitoEnCapa(r, capas[r.PlantillaId])).ToList();
        var niveles = new Dictionary<Guid, NivelContratoDto>();
        var incluidos = new Dictionary<Guid, NivelContratoDto>();
        var noAplican = new HashSet<Guid>();
        // Depende solo del ámbito efectivo del lector, nunca de si hay otras plantillas en este contrato.
        var mostrarConjunto = await alcanceDatos.AlcanzaElTenantEnteroAsync(cancellationToken);
        var efectivos = Enum.GetValues<EntidadRequisito>().SelectMany(entidad =>
            ResolucionRequisitosPorCapas.ResolverConNoAplica(
                enCapa, contrato.Id, contrato.PaisEmpresaContratista, vigentes, [], ajustes, entidad, null, null, hoy));
        foreach (var tipo in efectivos)
        {
            noAplican.UnionWith(tipo.NivelesNoAplica.Select(c => c.Requisito.Id));
            // Un vehículo o máquina no cuenta para la entrada, diga lo que diga su requisito.
            var cuentaParaLaEntrada = tipo.Entidad != EntidadRequisito.VehiculoOMaquina;
            foreach (var nivel in tipo.Niveles)
            {
                var efectivo = new NivelContratoDto(nivel.Vigencias, conTolerancia.Contains(tipo.TipoDocumentoId) ? nivel.ToleranciaDias : 0,
                    cuentaParaLaEntrada && nivel.BloqueaAcceso, mostrarConjunto ? tipo.CubreNiveles : null,
                    mostrarConjunto ? cuentaParaLaEntrada && tipo.BloqueaAcceso : null);
                if (nivel.Requisito is { } requisito) niveles[requisito.Id] = efectivo;
                else incluidos[tipo.TipoDocumentoId] = efectivo;
            }
        }

        // El país excluye un requisito de Empresa cuente hoy o no su Actividad: se mira aparte para no perder ese motivo.
        var exigiblesFueraDePeriodo = sinActividadHoy.Count == 0
            ? []
            : ResolucionRequisitosPorCapas.ResolverConNoAplica(
                    requisitos.Where(r => sinActividadHoy.Contains(r.PlantillaId)).Select(r => new RequisitoEnCapa(r, capas[r.PlantillaId])).ToList(),
                    contrato.Id, contrato.PaisEmpresaContratista, vigentes, [], [], EntidadRequisito.Empresa, null, null, hoy)
                .SelectMany(t => t.Niveles.Select(n => n.Requisito?.Id).OfType<Guid>().Concat(t.NivelesNoAplica.Select(c => c.Requisito.Id)))
                .ToHashSet();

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
        // El nombre es auxiliar. Un fallo del catálogo deja sin acciones solo las filas de Actividad.
        var actividades = await NombresActividadesAsync(actividadIds, cancellationToken);
        var nombresDeCapa = plantillas.ToDictionary(p => p.Id, p =>
            p.ActividadId is { } actividad ? actividades?.GetValueOrDefault(actividad)
            : p.RiesgoId is { } riesgo ? riesgos.GetValueOrDefault(riesgo) : null);
        var filas = requisitos
            .Select(r => new RequisitoNoAplicaContratoDto(
                r.Id, r.PlantillaId, capas[r.PlantillaId], r.TipoDocumentoId,
                Nombre(r.TipoDocumentoId), r.Entidad, r.TiposContratacion, r.Origen, r.NivelOrigen,
                r.BloqueaAcceso, AdmiteNoAplica: r.NivelOrigen != NivelExigencia.N1, porRequisito[r.Id].ToList())
            {
                CapaNombre = nombresDeCapa[r.PlantillaId],
                ActividadId = actividadPorPlantilla[r.PlantillaId],
                ActividadSinIdentificar = actividades is null && actividadPorPlantilla[r.PlantillaId] is not null,
                Ajustes = modificaciones[r.Id].ToList(),
                NivelHoy = niveles.GetValueOrDefault(r.Id),
                // El motor filtra por país antes de separar los niveles exigidos de los que tienen «No aplica».
                ExcluidoPorPais = r.Entidad == EntidadRequisito.Empresa && !niveles.ContainsKey(r.Id) && !noAplican.Contains(r.Id)
                    && !exigiblesFueraDePeriodo.Contains(r.Id),
                SinActividadHoy = sinActividadHoy.Contains(r.PlantillaId),
                ModoPlantilla = r.ModoVigencia,
                MesesPlantilla = r.VigenciaMeses,
                ToleranciaPlantilla = r.ToleranciaDias,
                AdmiteTolerancia = conTolerancia.Contains(r.TipoDocumentoId),
            })
            .OrderBy(f => f.Entidad).ThenBy(f => f.TipoDocumentoNombre, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(f => f.Capa).ThenBy(f => f.CapaNombre, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.RequisitoId)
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

    private async Task<Dictionary<Guid, string>?> NombresActividadesAsync(List<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
        try
        {
            // Como en la pestaña Actividades, la homonimia se decide en el catálogo activo,
            // aunque la otra Actividad no tenga plantilla en este contrato.
            var filas = await catalogo.CatalogoActividades.Where(a => a.Activa)
                .Select(a => new { a.Id, a.Nombre, a.Codigo }).ToListAsync(cancellationToken);
            var repetidos = filas.GroupBy(a => a.Nombre, StringComparer.CurrentCultureIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
            var solicitadas = ids.ToHashSet();
            return filas.Where(a => solicitadas.Contains(a.Id))
                .ToDictionary(a => a.Id, a => repetidos.Contains(a.Nombre) ? $"{a.Nombre} ({a.Codigo})" : a.Nombre);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
