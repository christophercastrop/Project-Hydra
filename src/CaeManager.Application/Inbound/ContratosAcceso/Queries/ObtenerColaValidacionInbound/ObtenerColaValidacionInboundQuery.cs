using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;

/// <summary>
/// La cola «Documentos por validar» del Gestor CAE del Tenant TCE. La paginación sigue al filtrado global en el servidor Blazor.
/// El universo es el mismo que ya define la lectura Inbound,
/// sin un segundo criterio: por cada contrato de acceso que el usuario puede validar (<see cref="LecturaInboundAutoridad"/>)
/// y con autorización vigente hoy, los Documentos autorizados por el listado agrupado de <see cref="ILectorDocumentosInbound"/>
/// sin veredicto en ventana (B-22) ni evidencia, salvo la evidencia sin fecha de subida cuyo original supera
/// el corte vigente y sin un «No apto» aceptado sin vencer. Una revalidación pendiente vuelve a mostrar
/// el original una sola vez con los niveles que requieren una decisión individual.
/// Los contratos de un Centro dado de baja no entran (<see cref="RecepcionDelCentro"/>).
/// IN-48 excluye las subidas anteriores al reingreso que ya no sirven para ninguna Participación vigente
/// del Tenant TEC. Cada listado deja su traza en el Tenant de la Empresa
/// contratista, como cualquier lectura Inbound.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerColaValidacionInboundQuery : IRequest<IReadOnlyList<DocumentoPendienteInboundDto>>
{
    internal bool SinAntecedentesNiLotes { get; init; }
    internal Guid? SoloCentroId { get; init; }
    public SimulacionPlazosValidacionInbound? SimularPlazos { get; init; }
}

/// <summary>Un Documento original pendiente de veredicto en un contrato de acceso, sin referencia de archivo.</summary>
/// <param name="TipoDocumentoId">
/// El único tipo no archivado del catálogo del Tenant TCE con el mismo nombre que el del original (sin espacios de los
/// bordes ni distinguir mayúsculas) y del ámbito de su sujeto (Trabajador o Empresa), el que lleva su evidencia. Null si
/// el catálogo no tiene ninguno o tiene más de uno: la correspondencia completa de tipos es de B-21, y sin tipo no hay
/// veredicto.
/// </param>
/// <param name="TrabajadorId">Null en un Documento de la Empresa propia del Tenant de la Empresa contratista.</param>
/// <param name="SubidoPorQuienValida">
/// D-12: quien mira la cola subió esta versión del original (<see cref="DocumentoInboundDto.SubidoPorQuienLee"/>). La fila
/// sigue en su cola, señalada, porque la puede rechazar; Validar la rechaza el Command.
/// </param>
/// <param name="SubidoUtc">Instante de subida de la versión original, que puede preceder a su entrada en la cola.</param>
public record DocumentoPendienteInboundDto(
    Guid ContratoAccesoId,
    Guid DocumentoOrigenId,
    string TipoDocumentoNombre,
    Guid? TipoDocumentoId,
    Guid? TrabajadorId,
    string? Titular,
    string? Identificador,
    string? EmpresaContratista,
    string? CifEmpresaContratista,
    string Centro,
    DateOnly FechaEmision,
    DateOnly? FechaVencimiento,
    EstadoVigenciaDocumento EstadoVigencia,
    bool SoloConclusionAptitud,
    bool SubidoPorQuienValida,
    DateTime SubidoUtc)
{
    public GrupoValidacionInboundDto? GrupoElegible { get; init; }
    /// <summary>Una validación de quien lee se descartó sin aplicarse al original de este contrato.</summary>
    public bool ValidacionDescartada { get; init; }
    public IReadOnlyList<RevalidacionPendienteInboundDto> Revalidaciones { get; init; } = [];
    public PreviaPlazoValidacionInbound? PreviaPlazo { get; init; }
    /// <summary>CA-18. Indica sustitución. La aptitud actual sigue dependiendo de la vigencia de las evidencias.</summary>
    public bool NuevaVersionEnRevision { get; init; }
    public IReadOnlyList<AntecedenteValidacionInboundDto> Anteriores { get; init; } = [];
}

/// <summary>Decisión firme del Tenant TCE. No contiene el original ni el texto libre del rechazo.</summary>
public sealed record AntecedenteValidacionInboundDto(DateTime DecisionEnUtc, EstadoEvidenciaInbound Estado,
    CausaRechazoEvidenciaInbound? Causa, DateOnly FechaEmision)
{
    public RevisionValidacionInbound? RevisionInicial { get; init; }
}

/// <summary>
/// Los contratos de la cola cambiaron en cada intento de leerla. No es una cola vacía: quien la pide lo trata como una lectura
/// fallida que se puede reintentar.
/// </summary>
public sealed class ColaValidacionCambianteException()
    : LecturaCambianteException("Inbound.ColaValidacionCambiante", "Los contratos de acceso cambiaron mientras se leía la cola de validación.");

public class ObtenerColaValidacionInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    ILectorDocumentosInbound lector,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IEmpresasQueryContext empresasContext,
    ICentrosQueryContext centrosContext,
    IAutorizacionInbound autorizacionInbound,
    IVeredictosInboundQueryContext veredictosContext,
    IAcreditacionLoteInbound? acreditacion = null,
    IActorAuditoria? actorAuditoria = null,
    IPendientesValidacionInboundQueryContext? indice = null,
    TimeProvider? reloj = null,
    IInvalidadorAlcance? invalidador = null)
    : IRequestHandler<ObtenerColaValidacionInboundQuery, IReadOnlyList<DocumentoPendienteInboundDto>>
{
    private const int IntentosDeLectura = 2;

    public async Task<IReadOnlyList<DocumentoPendienteInboundDto>> Handle(
        ObtenerColaValidacionInboundQuery request, CancellationToken cancellationToken)
    {
        // Cada intento vuelve a decidir la autoridad desde cero: un contrato que ya no se puede leer no vuelve a entrar.
        for (var intento = 0; intento < IntentosDeLectura; intento++)
        {
            if (await LeerAsync(request, cancellationToken) is { } cola)
                return cola;
        }

        throw new ColaValidacionCambianteException();
    }

    /// <summary>La cola, o null si algún contrato cambió durante la lectura y no se puede entregar.</summary>
    private async Task<IReadOnlyList<DocumentoPendienteInboundDto>?> LeerAsync(
        ObtenerColaValidacionInboundQuery request, CancellationToken cancellationToken)
    {
        // La cola es de quien valida: sin ValidarInbound (B-03) no se lista nada ni se toca el lector, como en el Command
        // que registra el veredicto. El rol Consulta lee Inbound, pero no tiene cola de validación.
        var cartera = invalidador ?? alcanceDatos as IInvalidadorAlcance;
        cartera?.Invalidar();
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuario || usuario == Guid.Empty)
            return [];
        ActorAuditoria? actor = actorAuditoria is null ? null : await actorAuditoria.ObtenerAsync();

        // La autoridad, antes de tocar el lector: lo que no pasa no se lista ni deja traza. Es la regla de
        // LecturaInboundAutoridad.PuedeLeerAsync resuelta en la consulta para todos los contratos a la vez (H-5).
        var legibles = await LecturaInboundAutoridad.LegiblesAsync(
            contratosContext.ContratosAcceso.Where(c => c.TenantContratistaId != null).ConCentroVigente(contratosContext),
            alcanceDatos, currentUser, cancellationToken);
        // Acotar antes de obtener los originales. Filtrar al final dejaría trazas de otros Centros en el Tenant TEC.
        if (request.SoloCentroId is { } centroElegido)
            legibles = legibles.Where(c => c.CentroId == centroElegido);
        var pendientes = RevalidacionesEnCola.Pendientes(plantillasContext, contratosContext);
        var contratos = await legibles.AsNoTracking()
            .Select(c => new
            {
                c.Id,
                c.TenantId,
                c.CentroId,
                c.TenantContratistaId,
                c.Version,
                Revisar = pendientes.Any(s => s.ContratoAccesoId == c.Id && s.TenantOrigenId == c.TenantContratistaId),
                Participaciones = c.Participaciones.Where(p => p.TenantContratistaId == c.TenantContratistaId).ToList()
            })
            .ToListAsync(cancellationToken);
        if (contratos.Count == 0)
            return [];

        // Por nombre y ámbito: un Documento de Trabajador nunca se empareja con un tipo de Empresa del mismo nombre. Con dos
        // candidatos no hay coincidencia única y la fila va sin tipo, como si el catálogo no tuviera ninguno.
        var tipos = await CatalogoValidacionInbound.LeerAsync(tiposContext, cancellationToken);

        // El lector comprueba las autorizaciones y lista los originales por lotes de contratos legibles.
        // Cada listado concedido deja su traza en el Tenant propietario, incluso sin pendientes.
        var contratoIds = contratos.Select(c => c.Id).ToArray();
        // B-22: un par con un veredicto previo en ventana ya está decidido y no admite otro veredicto (EnVentana) hasta que se
        // deshaga, se materialice o se descarte; no vuelve a la cola mientras tanto. Las evidencias y los veredictos en ventana
        // se leen en una sola sentencia (UNION ALL), con una sola instantánea: la materialización crea la evidencia y saca el
        // veredicto de su ventana en la misma transacción, así que la sentencia ve uno de los dos. Con dos lecturas, una
        // materialización confirmada entre ellas dejaría el par sin ninguno y lo devolvería a la cola.
        var hoy = DiaDeNegocio.Hoy();
        var lectura = await evidenciasContext.EvidenciasInbound
                .Where(e => contratoIds.Contains(e.ContratoAccesoId))
                .Select(ValoradorRequisitoInbound.ConPosibleBloqueoDeRevalidacion((e, bloquea) => new
                {
                    EvidenciaId = e.Id,
                    Descartada = false,
                    e.ContratoAccesoId,
                    e.DocumentoOrigenId,
                    e.TenantOrigenId,
                    e.TipoDocumentoId,
                    e.TrabajadorOrigenId,
                    e.FechaEmision,
                    e.FechaVencimiento,
                    e.SubidoEnUtc,
                    e.SoloConclusionAptitud,
                    e.CriteriosIncumplidos,
                    e.IdentidadConfirmada,
                    Rechazada = e.Estado == EstadoEvidenciaInbound.Rechazada,
                    CausaRechazo = e.Estado == EstadoEvidenciaInbound.Rechazada ? e.CausaRechazo : null,
                    DecisionEnUtc = e.Estado == EstadoEvidenciaInbound.Rechazada ? e.RechazadaEnUtc : e.ValidadaEnUtc,
                    PosibleBloqueo = bloquea,
                    RecuperablePorCorte = e.SubidoEnUtc == null
                }))
                .Concat(veredictosContext.VeredictosInbound
                    .Where(v => contratoIds.Contains(v.ContratoAccesoId)
                        && (v.Estado == EstadoVeredictoInbound.EnVentana
                            || (!request.SinAntecedentesNiLotes && v.Estado == EstadoVeredictoInbound.Descartado
                                && v.Tipo == TipoVeredictoInbound.Validado && v.RegistradoPorUsuarioId == usuario)))
                    .Select(v => new
                    {
                        EvidenciaId = Guid.Empty,
                        Descartada = v.Estado == EstadoVeredictoInbound.Descartado,
                        v.ContratoAccesoId,
                        v.DocumentoOrigenId,
                        v.TenantOrigenId,
                        TipoDocumentoId = Guid.Empty,
                        TrabajadorOrigenId = (Guid?)null,
                        FechaEmision = default(DateOnly),
                        FechaVencimiento = (DateOnly?)null,
                        SubidoEnUtc = (DateTime?)null,
                        SoloConclusionAptitud = false,
                        CriteriosIncumplidos = (FallosValidacionInbound?)null,
                        IdentidadConfirmada = (bool?)null,
                        Rechazada = false,
                        CausaRechazo = (CausaRechazoEvidenciaInbound?)null,
                        DecisionEnUtc = (DateTime?)null,
                        PosibleBloqueo = false,
                        RecuperablePorCorte = false
                    }))
                .ToListAsync(cancellationToken);
        // El descarte solo informa si el original vuelve a estar visible. Nunca cierra el par ni acredita una versión.
        var descartadas = lectura.Where(e => e.Descartada)
            .Select(e => (e.ContratoAccesoId, e.TenantOrigenId, e.DocumentoOrigenId)).ToHashSet();
        var registros = lectura.Where(e => !e.Descartada);
        var conVeredictoPorContrato = registros.ToLookup(e => e.ContratoAccesoId);
        // La ventana de veredicto y las evidencias sin fecha de subida no acreditan una versión anterior.
        var anteriores = request.SinAntecedentesNiLotes ? null : registros.Where(e => e.SubidoEnUtc.HasValue && !e.SoloConclusionAptitud)
            .ToLookup(e => (e.ContratoAccesoId, e.TenantOrigenId, e.TipoDocumentoId, e.TrabajadorOrigenId));
        var conCorte = contratos.Where(c => c.Participaciones.Any(p => p.VigenteEn(hoy) && p.CorteRequisitosEnUtc != null))
            .Select(c => c.Id).ToHashSet();
        var certificados = registros.Where(e => e.RecuperablePorCorte && e.PosibleBloqueo && conCorte.Contains(e.ContratoAccesoId))
            .Select(e => new ValoradorRequisitoInbound.Certificado(e.ContratoAccesoId, e.DocumentoOrigenId,
                e.TipoDocumentoId, e.TrabajadorOrigenId, e.FechaEmision, e.FechaVencimiento)).ToList();
        var bloqueados = await ValoradorRequisitoInbound.BloqueadosPorVigenciaAsync(
            contratosContext, plantillasContext, tiposContext, certificados, hoy, cancellationToken);

        // SQL autoriza por Tenant TEC distinto. Para presentar la Empresa contratista, todas sus Participaciones
        // vigentes (D3) deben identificar la misma Empresa. Sin acuerdo se conserva cada original sin nombrarla.
        var empresaPorContrato = contratos.ToDictionary(c => c.Id, c =>
        {
            var vigentes = c.Participaciones.Where(p => p.VigenteEn(hoy))
                .Select(p => p.EmpresaContratistaId).Distinct().ToArray();
            return vigentes is [var unica] ? (Guid?)unica : null;
        });
        var empresaIds = empresaPorContrato.Values.OfType<Guid>().Distinct().ToArray();
        var presentables = await EmpresasContratistasInbound.ParaPresentacionAsync(
            empresasContext.Empresas, alcanceDatos, currentUser, cancellationToken);
        var empresas = (await presentables
                .Where(e => empresaIds.Contains(e.Id))
                .Select(e => new { e.Id, e.RazonSocial, e.Cif })
                .ToListAsync(cancellationToken))
            .ToDictionary(e => e.Id);
        var centroIds = contratos.Select(c => c.CentroId).Distinct().ToArray();
        var centros = (await centrosContext.Centros
                .Where(c => centroIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Nombre })
                .ToListAsync(cancellationToken))
            .ToDictionary(c => c.Id, c => c.Nombre);

        var cola = new List<DocumentoPendienteInboundDto>();
        var lecturaLote = !request.SinAntecedentesNiLotes && actorAuditoria is not null && acreditacion is not null
            && !await GuardaD12.HayImpersonacionAsync(actorAuditoria)
            ? acreditacion : null;
        var candidatos = new List<(int Fila, ElementoLoteValidacionInbound Elemento, AcreditacionLoteInbound Datos)>();
        var planificador = request.SimularPlazos is { } regla
            ? await PlanificadorValidacionInbound.PrepararAsync(regla, (reloj ?? TimeProvider.System).GetUtcNow().UtcDateTime,
                indice, contratos.Where(c => c.Participaciones.Count(p => p.VigenteEn(hoy)) == 1)
                    .Select(c => c.Id).ToArray(), cancellationToken)
            : null;
        var porContrato = await lector.DocumentosAutorizadosAsync(contratoIds, cancellationToken);
        var revisiones = await RevalidacionesEnCola.LeerAsync(legibles,
            contratos.Where(c => c.Revisar).ToDictionary(c => c.Id, c => c.Version), porContrato,
            contratosContext, plantillasContext, tiposContext, evidenciasContext, tipos,
            registros.Where(e => e.SoloConclusionAptitud)
                .Select(e => (e.ContratoAccesoId, e.TenantOrigenId, e.TrabajadorOrigenId, e.TipoDocumentoId)),
            hoy, cancellationToken);
        foreach (var contrato in contratos)
        {
            if (!porContrato.TryGetValue(contrato.Id, out var documentos) || documentos.Count == 0)
                continue;

            var vigentes = contrato.Participaciones.Where(p => p.VigenteEn(hoy)).ToList();
            // Solo se recupera la evidencia sin fecha de la misma Participación con corte. El filtro
            // del original exige además una subida posterior. Una ventana o la revalidación cierran el par.
            var conVeredicto = conVeredictoPorContrato[contrato.Id]
                .Where(e => !e.RecuperablePorCorte || e.TenantOrigenId != contrato.TenantContratistaId
                    || bloqueados.Contains((contrato.Id, e.DocumentoOrigenId)) || vigentes is not [{ CorteRequisitosEnUtc: not null }])
                .Select(e => e.DocumentoOrigenId).ToHashSet();
            var empresa = empresaPorContrato[contrato.Id] is { } id ? empresas.GetValueOrDefault(id) : null;
            var centro = centros.GetValueOrDefault(contrato.CentroId);

            foreach (var documento in documentos)
            {
                var niveles = revisiones.GetValueOrDefault((contrato.Id, documento.DocumentoId));
                if (conVeredicto.Contains(documento.DocumentoId) != (niveles is not null))
                    continue;

                if (vigentes.Count > 0 && !vigentes.Any(p => p.AdmiteSubida(documento.SubidoUtc)))
                    continue;

                var deTrabajador = documento.TrabajadorId is not null;
                var tipo = tipos.Resolver(documento);
                cola.Add(new DocumentoPendienteInboundDto(
                    contrato.Id,
                    documento.DocumentoId,
                    documento.TipoDocumentoNombre,
                    tipo?.Id,
                    documento.TrabajadorId,
                    deTrabajador
                        ? $"{documento.TrabajadorNombre} {documento.TrabajadorApellidos}".Trim()
                        : empresa?.RazonSocial,
                    deTrabajador ? documento.TrabajadorDni : empresa?.Cif,
                    empresa?.RazonSocial,
                    empresa?.Cif,
                    centro ?? string.Empty,
                    documento.FechaEmision,
                    documento.FechaVencimiento,
                    documento.EstadoVigencia,
                    // Basta un tipo para tratarlo como certificado en pantalla; si el otro no lo es, el Command no copia nada y dice qué hacer.
                    documento.SoloConclusionAptitud || tipo?.SoloConclusionAptitud == true,
                    documento.SubidoPorQuienLee,
                    documento.SubidoUtc)
                {
                    Revalidaciones = niveles ?? [],
                    ValidacionDescartada = contrato.TenantContratistaId is { } tenantTec
                        && descartadas.Contains((contrato.Id, tenantTec, documento.DocumentoId)),
                    NuevaVersionEnRevision = niveles is null && documento.EvidenciaAnteriorId is { } previa && previa != Guid.Empty
                        && tipo is { RevelaSalud: false, SoloConclusionAptitud: false } && !documento.SoloConclusionAptitud
                        && vigentes is [var actual] && contrato.TenantContratistaId is { } tec
                        && conVeredictoPorContrato[contrato.Id].Any(e => e.EvidenciaId == previa && !e.Rechazada
                            && !e.SoloConclusionAptitud && e.TenantOrigenId == tec && e.TipoDocumentoId == tipo.Id
                            && e.TrabajadorOrigenId == documento.TrabajadorId && e.DocumentoOrigenId != documento.DocumentoId
                            && (e.SubidoEnUtc is null || e.SubidoEnUtc <= documento.SubidoUtc) && actual.AdmiteSubida(e.SubidoEnUtc)),
                    Anteriores = anteriores is not null && tipo is { RevelaSalud: false, SoloConclusionAptitud: false }
                        && !documento.SoloConclusionAptitud && vigentes is [var participacion]
                        && contrato.TenantContratistaId is { } origen
                        ? anteriores[(contrato.Id, origen, tipo.Id, documento.TrabajadorId)]
                            .Where(e => e.DocumentoOrigenId != documento.DocumentoId
                                && e.SubidoEnUtc < documento.SubidoUtc && e.DecisionEnUtc < documento.SubidoUtc
                                && participacion.AdmiteSubida(e.SubidoEnUtc))
                            .OrderByDescending(e => e.DecisionEnUtc).ThenBy(e => e.DocumentoOrigenId)
                            .Select(e => new AntecedenteValidacionInboundDto(e.DecisionEnUtc!.Value,
                                e.Rechazada ? EstadoEvidenciaInbound.Rechazada : EstadoEvidenciaInbound.Aceptada,
                                e.CausaRechazo, e.FechaEmision)
                            {
                                RevisionInicial = e.CriteriosIncumplidos is { } fallos && e.IdentidadConfirmada is { } confirmada
                                    ? new RevisionValidacionInbound(fallos, confirmada) : null
                            })
                            .ToArray()
                        : []
                });

                if (niveles is not null || lecturaLote is null || tipo is null || !deTrabajador || cola[^1].SoloConclusionAptitud || documento.SubidoPorQuienLee)
                    continue;

                var elemento = new ElementoLoteValidacionInbound(contrato.TenantId, contrato.CentroId, contrato.Id,
                    documento.DocumentoId, documento.TrabajadorId, tipo.Id);
                var datos = await lecturaLote.ObtenerAsync(elemento, cancellationToken);
                if (datos is not null && datos.Admite(elemento))
                    candidatos.Add((cola.Count - 1, elemento, datos));
            }
        }

        foreach (var grupo in candidatos.GroupBy(c => new
        {
            c.Elemento.TenantTceId,
            c.Elemento.DocumentoOrigenId,
            c.Elemento.TrabajadorId,
            c.Elemento.TipoDocumentoId,
            c.Datos.PlantillaId,
            c.Datos.RequisitoId,
            c.Datos.HuellaOriginal,
            cola[c.Fila].FechaEmision,
            cola[c.Fila].FechaVencimiento
        }))
        {
            // Q1: el primer contrato de cada Centro va en la primera tanda, el segundo en la siguiente, etc.
            var tandas = grupo.OrderBy(c => c.Elemento.ContratoAccesoId)
                .GroupBy(c => c.Elemento.CentroId)
                .SelectMany(centro => centro.Select((candidato, tanda) => (candidato, tanda)))
                .GroupBy(c => c.tanda, c => c.candidato);
            foreach (var lote in tandas.SelectMany(tanda => tanda.Chunk(AcreditacionLoteInbound.Maximo)))
            {
                if (!ReglaLoteValidacionInbound.EsLoteValido(lote.Select(c => c.Elemento).ToArray()))
                    continue;
                var dto = new GrupoValidacionInboundDto(grupo.Key.TrabajadorId!.Value, grupo.Key.PlantillaId,
                    grupo.Key.RequisitoId, lote.Select(c => c.Elemento.ContratoAccesoId).ToArray());
                foreach (var candidato in lote)
                    cola[candidato.Fila] = cola[candidato.Fila] with { GrupoElegible = dto };
            }
        }

        // Los lotes pueden vincular varias filas. Si cambia un contrato se descarta la instantánea entera. También sin filas: el
        // propio cambio puede haberlas dejado fuera, y entonces la cola no está vacía.
        cartera?.Invalidar();
        if (await currentUser.ObtenerUsuarioActualIdAsync() != usuario
            || actorAuditoria is not null && await actorAuditoria.ObtenerAsync() != actor
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return [];
        var esperados = contratos.ToDictionary(c => c.Id, c => (c.TenantId, c.CentroId, c.TenantContratistaId, c.Version));
        var actuales = await LecturaInboundAutoridad.LegiblesAsync(
            contratosContext.ContratosAcceso.Where(c => contratoIds.Contains(c.Id)).ConCentroVigente(contratosContext),
            alcanceDatos, currentUser, cancellationToken);
        var comprobados = await actuales.AsNoTracking().Select(c => new { c.Id, c.TenantId, c.CentroId, c.TenantContratistaId, c.Version })
            .ToListAsync(cancellationToken);
        if (comprobados.Count != esperados.Count || comprobados.Any(c =>
            esperados[c.Id] != (c.TenantId, c.CentroId, c.TenantContratistaId, c.Version)))
            return null;
        return cola.Count == 0 ? [] : planificador?.Ordenar(cola) ?? cola;
    }
}
