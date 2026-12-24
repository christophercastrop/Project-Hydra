using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using MediatR;
using Microsoft.EntityFrameworkCore;
using EstadoVigenciaTec = CaeManager.Domain.Documentos.EstadoDocumento;

using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

internal sealed class HandlerRequerimientosTecAnterior(
    ILectorRequerimientosTec lector,
    IConsentimientoLecturaQueryContext consentimientoContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IEmpresasQueryContext empresasContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IDocumentosQueryContext documentosContext,
    IConfiguracionQueryContext configuracionContext,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound,
    ILectorVeredictosTec lectorVeredictos,
    ReferenciasCorreccionTec? referencias = null)
    : IRequestHandler<ObtenerRequerimientosTecQuery, IReadOnlyList<RequerimientoTecDto>>
{
    private const string EntidadEmpresa = "Empresa";
    private const string EntidadTrabajador = "Trabajador";

    public async Task<IReadOnlyList<RequerimientoTecDto>> Handle(ObtenerRequerimientosTecQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return request.AvisarSinPermiso ? throw new AccesoListadoDenegadoException() : [];

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return request.AvisarSinPermiso ? throw new AccesoListadoDenegadoException() : [];

        // C-1: una reasignación entre X-2 y EF no puede separar el «No aplica» de la asignación que se evalúa.
        var (requisitos, asignados) = await lector.ConRequisitosEnInstantaneaAsync(consentimientoContext, async (filas, tenantTcePorContrato, contexto, ct) =>
        {
            // Una capa individual nunca se reparte entre todos los Trabajadores del contrato.
            var delContrato = filas.Where(r => r.CapaPlantilla != nameof(TipoPlantillaRequisitos.PorPuesto)
                && (request.ContratoDelPlanId is null || r.ContratoAccesoId == request.ContratoDelPlanId)).ToList();
            var contratoYCentro = delContrato.Select(r => (r.ContratoAccesoId, r.CentroId)).ToHashSet();
            var contratos = contratoYCentro.Select(c => c.ContratoAccesoId).Distinct().ToList();
            var asignaciones = contratos.Count == 0 ? [] : await contexto.AsignacionesTrabajadorContratoAcceso
                .Where(a => contratos.Contains(a.ContratoAccesoId) && a.RetiradaEnUtc == null
                    && (a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar
                        || a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada))
                .Select(a => new { a.Id, a.TenantTceId, a.ContratoAccesoId, a.CentroId, a.TrabajadorId, a.Estado })
                .ToListAsync(ct);
            return (delContrato, asignaciones
                .Where(a => contratoYCentro.Contains((a.ContratoAccesoId, a.CentroId))
                    && tenantTcePorContrato.TryGetValue(a.ContratoAccesoId, out var tenantTceId)
                    && a.TenantTceId == tenantTceId)
                .ToList());
        }, cancellationToken);
        if (requisitos.Count == 0)
            return [];

        var hoy = DiaDeNegocio.Hoy();

        // Sin recorte por cartera, como el resto de AutorizacionesLectura: solo lee el Administrador del Tenant TEC
        // (AutorizacionLecturaAutoridad), cuyo alcance de datos es el Tenant entero. Si la autoridad se abre a otro rol,
        // esta Query tiene que recortar por IAlcanceDatosService (lo recuerdan las redes de cartera de lectura y escritura).
        var trabajadorIds = asignados.Select(a => a.TrabajadorId).Distinct().ToList();
        var trabajadores = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIds.Contains(t.Id) && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
            .Select(t => new { t.Id, t.Nombre, t.Apellidos, t.EmpresaId, t.TipoContratacion })
            .ToListAsync(cancellationToken);
        var trabajadoresPorId = trabajadores.ToDictionary(t => t.Id);

        // EP-6: la Empresa propia solo es sujeto si es la única Empresa propia no eliminada del Tenant TEC.
        var propias = await empresasContext.Empresas
            .Where(e => e.EsPropia && !e.EstaEliminado)
            .Select(e => new { e.Id, e.RazonSocial })
            .Take(2)
            .ToListAsync(cancellationToken);
        var empresaPropia = propias.Count == 1 ? propias[0] : null;

        var empresaIds = trabajadoresPorId.Values.Where(t => t.EmpresaId is not null).Select(t => t.EmpresaId!.Value).Distinct().ToList();
        var nombresEmpresa = await empresasContext.Empresas
            .Where(e => empresaIds.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);

        var confirmados = asignados.Where(a => a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
            .GroupBy(a => (a.ContratoAccesoId, a.TrabajadorId)).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().Id);
        var trabajadoresPorContrato = asignados
            .Where(a => trabajadoresPorId.ContainsKey(a.TrabajadorId))
            .GroupBy(a => a.ContratoAccesoId)
            .ToDictionary(g => g.Key, g => g.Select(a => a.TrabajadorId).Distinct().ToList());

        // D1: el tipo propio se empareja por el nombre exacto del catálogo del Tenant TCE.
        var nombresTipo = requisitos.Select(r => r.TipoDocumentoNombre).Distinct().ToList();
        // La base compara con su intercalación; el emparejamiento exacto se hace en memoria.
        var tiposPropios = await tiposDocumentoContext.TiposDocumento
            .Where(t => nombresTipo.Contains(t.Nombre))
            .Select(TipoPropioParaRequerimientoTec.Proyeccion)
            .ToListAsync(cancellationToken);
        var tipoIds = tiposPropios.Select(t => t.Id).ToList();
        var tiposPorNombre = tiposPropios.ToLookup(t => t.Nombre, StringComparer.Ordinal);

        var sujetoTrabajadorIds = trabajadoresPorId.Keys.ToList();
        var empresaPropiaId = empresaPropia?.Id;
        var operativos = documentosContext.Documentos.Operativos();
        var versiones = request.ConVeredictos ? SustitucionesInbound.Versiones(documentosContext) : operativos;
        var documentos = tipoIds.Count == 0
            ? []
            : await versiones
                .Where(d => tipoIds.Contains(d.TipoDocumentoId)
                            && d.AnonimizadoEnUtc == null
                            && ((d.TrabajadorId != null && sujetoTrabajadorIds.Contains(d.TrabajadorId.Value))
                                || (empresaPropiaId != null && d.EmpresaId == empresaPropiaId)))
                .Select(d => new
                {
                    d.Id,
                    Operativo = !request.ConVeredictos || operativos.Any(o => o.Id == d.Id),
                    d.Version,
                    d.TipoDocumentoId,
                    d.TrabajadorId,
                    d.EmpresaId,
                    d.EstadoVigencia,
                    d.FechaVencimiento,
                    d.FechaEmision,
                    d.CreadoEnUtc,
                    d.EsRenuncia,
                    Sucesor = d.SustituidoPorDocumentoId,
                })
                .ToListAsync(cancellationToken);

        var parametros = await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken);

        // La última aceptación puede ser de un documento de baja que el filtro operativo ya no devuelve.
        IReadOnlyList<VeredictoConEnlaceTec> filasVisibles = request.ConVeredictos
            ? await lectorVeredictos.VeredictosConEnlacesAsync(cancellationToken) : [];
        var conocidos = documentos.Select(d => d.Id).ToHashSet();
        foreach (var fila in filasVisibles)
        {
            var v = fila.Veredicto;
            if (fila.Baja is not { } baja || v.FechaEmision is not { } emision || !conocidos.Add(v.DocumentoOrigenId))
                continue;

            // Una baja puede acreditar o unir dos aceptaciones si luego se rechazó. Nunca
            // figura entre los originales operativos que se pueden editar o sustituir.
            documentos.Add(new
            {
                Id = v.DocumentoOrigenId,
                Operativo = false,
                Version = Guid.Empty,
                baja.TipoDocumentoId,
                baja.TrabajadorId,
                baja.EmpresaId,
                EstadoVigencia = VigenciaDocumento.DesdeFechaOpcional(v.FechaVencimiento).Estado,
                v.FechaVencimiento,
                FechaEmision = emision,
                baja.CreadoEnUtc,
                EsRenuncia = false,
                Sucesor = (Guid?)null
            });
        }
        // La única forma de crear una referencia: versión y fechas salen siempre de la fila de ese mismo documento.
        OriginalParaCorreccionTec ReferenciaDe(Guid documentoId)
        {
            var d = documentos.Single(d => d.Id == documentoId);
            return new(d.Id, d.Version) { Fechas = new(d.CreadoEnUtc, d.FechaEmision) };
        }

        var veredictos = filasVisibles.ToDictionary(f =>
            (f.Veredicto.ContratoAccesoId, f.Veredicto.TipoDocumentoId, f.Veredicto.DocumentoOrigenId));

        // Decisión del 2026-12-18: solo la cadena explícita de sustituciones enlaza un documento
        // nuevo con el original aceptado; un alta independiente nunca lo releva.
        var sucesores = documentos.Where(d => d.Sucesor is { })
            .ToDictionary(d => d.Id, d => d.Sucesor!.Value);
        bool SucedeA(Guid origen, Guid id)
        {
            var vistos = new HashSet<Guid> { origen };
            for (var actual = origen; sucesores.TryGetValue(actual, out var siguiente) && vistos.Add(siguiente); actual = siguiente)
                if (siguiente == id)
                    return true;
            return false;
        }

        Documental? Evaluar(IReadOnlyList<RequisitoTecDto> niveles, Guid? trabajadorId, Guid? empresaId)
        {
            // Un documento general no cubre un nivel que pide uno específico, así que tampoco el requerimiento que lo fusiona.
            if (!CriterioSubidaRequerimientoTec.AdmiteDocumentoGeneral(niveles.Select(n => n.AmbitoDocumento)))
                return null;

            var idsDelTipo = tiposPorNombre[niveles[0].TipoDocumentoNombre].Where(t => t.EsLegible)
                .Select(t => t.Id).ToHashSet();
            // IN-48: el corte afecta también a lo que esperaba validación, antes de elegir el documento efectivo.
            var participacion = niveles[0];
            var candidatos = documentos
                .Where(d => idsDelTipo.Contains(d.TipoDocumentoId)
                            && ParticipacionContratoAcceso.AdmiteSubida(
                                participacion.TratamientoReingreso, participacion.ReingresoEnUtc, d.CreadoEnUtc)
                            && (trabajadorId is not null ? d.TrabajadorId == trabajadorId : d.EmpresaId == empresaId));

            // El documento efectivo representa al par (tipo, sujeto); el orden es el único de DocumentoEfectivo.
            var ordenados = DocumentoEfectivo.Ordenar(
                candidatos, d => d.EstadoVigencia, d => d.FechaVencimiento, d => d.FechaEmision, d => d.CreadoEnUtc, d => d.Id,
                d => d.EsRenuncia, hoy);
            var contrato = niveles[0].ContratoAccesoId;
            var tipoTce = niveles[0].TipoDocumentoId;
            var evaluables = ordenados.Select(d =>
            {
                var fila = veredictos.GetValueOrDefault((contrato, tipoTce, d.Id));
                return (Documento: d, Veredicto: fila?.Veredicto, Fila: fila);
            }).ToList();
            var cadena = SustitucionesInbound.DelRequerimiento(evaluables.Select(d => d.Fila).OfType<VeredictoConEnlaceTec>());
            var vigentes = evaluables.Where(d => d.Documento.Operativo &&
                DocumentoEfectivo.ValidoHoy(d.Documento.EstadoVigencia, d.Documento.FechaVencimiento, hoy, d.Documento.EsRenuncia)).ToList();
            var aceptados = evaluables.Where(d => cadena.Cuenta(d.Documento.Id)).ToList();
            if (aceptados.Count > 0)
            {
                var bloqueantes = niveles.Where(nivel => nivel.BloqueaAcceso).ToList();
                // La tolerancia del catálogo del Tenant TCE permite el acceso sin prorrogar el vencimiento que ve el Tenant TEC.
                var porNivel = niveles.Select(nivel =>
                {
                    var plazos = VigenciasDe(nivel).ToList();
                    var opciones = aceptados.Select(d =>
                    {
                        var v = d.Veredicto!;
                        var revision = v.Revisiones?.SingleOrDefault(r => r.RequisitoId == nivel.RequisitoId);
                        var resultado = ValoradorRequisitoInbound.ValorarVigencias(plazos,
                            v.TipoTceAdmiteTolerancia ? nivel.ToleranciaDias ?? 0 : 0, v.FechaEmision!.Value, v.FechaVencimiento, hoy);
                        return (Original: d, Revision: revision, Resultado: resultado);
                    }).ToList();
                    // Si dos originales acreditan el mismo nivel, una revisión pendiente del primero
                    // no debe ocultar la aprobación vigente del segundo.
                    var disponibles = opciones.Where(o => o.Revision is null or { Estado: EstadoRevisionNivelTec.Validada }).ToList();
                    var pendientes = opciones.Where(o => o.Revision?.Estado == EstadoRevisionNivelTec.Pendiente
                        && o.Resultado.Estado != EstadoAptitudInbound.NoApto).ToList();
                    // Si la aceptación anterior venció, la tarea corresponde a la revisión del original
                    // todavía vigente. ParaSubsanar exige además que sea único antes de ofrecer su versión.
                    var subsanables = opciones.Where(o => o.Revision?.Estado is EstadoRevisionNivelTec.Rechazada or EstadoRevisionNivelTec.Incompleta
                        && o.Resultado.Estado != EstadoAptitudInbound.NoApto).ToList();
                    var candidatas = disponibles.Any(o => o.Resultado.Estado != EstadoAptitudInbound.NoApto) ? disponibles
                        : pendientes.Count > 0 ? pendientes
                        : subsanables.Count > 0 ? subsanables
                        : disponibles.Count > 0 ? disponibles : opciones;
                    var mejor = ValoradorRequisitoInbound.MejorEvidencia(candidatas, o => o.Resultado).Evidencia;
                    return (Nivel: nivel, mejor.Original, mejor.Revision, mejor.Resultado);
                }).ToList();
                var revisiones = porNivel.Where(n => n.Revision is not null).ToDictionary(n => n.Nivel.RequisitoId, n => n.Revision!);
                var exigidos = porNivel.Where(n => bloqueantes.Count == 0 || n.Nivel.BloqueaAcceso).ToList();
                var impedimento = exigidos.Where(n => n.Revision is { Estado: not EstadoRevisionNivelTec.Validada })
                    .OrderBy(n => n.Revision!.Estado == EstadoRevisionNivelTec.Pendiente)
                    .ThenByDescending(n => n.Revision!.FechaUtc).FirstOrDefault();
                var peor = ValoradorRequisitoInbound.PeorNivel(exigidos, n => n.Resultado);
                var evidencia = peor.Original;
                var valoracion = peor.Resultado;

                var sustitutas = evaluables.Where(d => d.Documento.Operativo
                    && d.Veredicto is { Estado: EstadoVeredictoTec.Rechazada }
                    && cadena.SustituyeAceptacion(d.Documento.Id)).Take(2).ToArray();
                if (sustitutas.Length == 0 && evidencia.Documento.Operativo
                    && (valoracion.Vencimiento < hoy || impedimento.Revision is not null))
                {
                    var referencia = impedimento.Revision is null ? evidencia.Documento : impedimento.Original.Documento;
                    // Una subida pendiente no desplaza la aceptación vencida. La revisión de un
                    // nivel sí puede exigir subsanar específicamente el original posterior.
                    if (impedimento.Revision is not null)
                    {
                        // Decisión del 2026-12-18: mientras la aceptación siga en vigor, un alta
                        // independiente no desplaza el veredicto que aplica el Tenant TCE; solo su sustituta.
                        var nuevo = vigentes.FirstOrDefault(d => d.Veredicto is null
                            && (valoracion.Vencimiento < hoy || SucedeA(referencia.Id, d.Documento.Id)) &&
                            (d.Documento.CreadoEnUtc > referencia.CreadoEnUtc
                            || d.Documento.CreadoEnUtc == referencia.CreadoEnUtc && d.Documento.FechaEmision > referencia.FechaEmision)).Documento;
                        if (nuevo is not null)
                            return DocumentalDe(VigenciaDocumento.Rehidratar(nuevo.EstadoVigencia, nuevo.FechaVencimiento), vigentes.Count, null) with
                            {
                                Revisiones = revisiones,
                                Pendiente = vigentes.Count == 1 ? ReferenciaDe(nuevo.Id) : null
                            };
                    }
                    var posterior = vigentes.FirstOrDefault(d =>
                        d.Veredicto is { Estado: EstadoVeredictoTec.Rechazada }
                        && (valoracion.Vencimiento < hoy || SucedeA(referencia.Id, d.Documento.Id))
                        && (d.Documento.CreadoEnUtc > referencia.CreadoEnUtc
                            || d.Documento.CreadoEnUtc == referencia.CreadoEnUtc
                            && d.Documento.FechaEmision > referencia.FechaEmision));
                    if (posterior.Veredicto is not null)
                        return DocumentalDe(VigenciaDocumento.Rehidratar(posterior.Documento!.EstadoVigencia, posterior.Documento.FechaVencimiento),
                            vigentes.Count, posterior.Veredicto) with
                        {
                            Rechazado = ParaSubsanar(posterior.Documento.Id, posterior.Veredicto.FechaVeredictoUtc,
                                posterior.Veredicto.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto, null),
                            Revisiones = revisiones
                        };
                }

                var vigencia = valoracion.Vencimiento is { } vence
                    ? VigenciaDocumento.VenceEl(vence)
                    : valoracion.Estado == EstadoAptitudInbound.Apto ? VigenciaDocumento.NoCaduca : VigenciaDocumento.SinConfirmar;
                // Decisión del 2026-12-18: renovar es sustituir. Si la aceptación venció y su original
                // sigue operativo y sin competidor, se renueva ese original en vez de dar de alta otro.
                var paraRenovar = vigentes.Count == 1
                    ? ReferenciaDe(vigentes[0].Documento.Id) with { EsRenovacion = true }
                    : vigentes.Count == 0 && evidencia.Documento.Operativo
                      && evidencia.Veredicto is { Estado: EstadoVeredictoTec.Aceptada }
                        ? ReferenciaDe(evidencia.Documento.Id) with { EsRenovacion = true }
                        : null;
                var pendienteNuevo = vigentes.Count == 1 && vigentes[0].Veredicto is null
                    ? ReferenciaDe(vigentes[0].Documento.Id) : null;
                var rechazoNuevo = vigentes.Count == 1 && vigentes[0].Veredicto is { Estado: EstadoVeredictoTec.Rechazada } rechazo
                    ? ParaSubsanar(vigentes[0].Documento.Id, rechazo.FechaVeredictoUtc,
                        rechazo.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto, null) : null;
                // El motivo sigue visible aunque otro original impida elegir automáticamente.
                // También se puede corregir la sustituta vencida si no compite con otro vigente.
                var rechazoSustituta = sustitutas is [var candidata] ? VeredictoDe(candidata.Veredicto) : null;
                if (vigentes.Count == 0 && rechazoSustituta is { } vencida)
                    rechazoNuevo = ReferenciaDe(vencida.DocumentoOrigenId) with
                    {
                        Rechazo = new(contrato, tipoTce, vencida.FechaVeredictoUtc, vencida.EsIncompleto, null)
                    };
                if (impedimento.Revision is { } revision)
                {
                    // La tolerancia del Tenant TCE no proporciona al Tenant TEC un original vigente que subsanar.
                    var renovar = vigentes.Count == 0 || valoracion.Estado == EstadoAptitudInbound.NoApto;
                    return DocumentalDe(vigencia, vigentes.Count, null) with
                    {
                        Revisiones = revisiones,
                        RequiereRenovacion = renovar,
                        RechazoSustituta = rechazoSustituta,
                        Renovacion = renovar ? paraRenovar : null,
                        Rechazado = rechazoNuevo ?? (!renovar && revision.Estado is EstadoRevisionNivelTec.Rechazada or EstadoRevisionNivelTec.Incompleta
                            ? ParaSubsanar(impedimento.Original.Documento.Id, revision.FechaUtc,
                                revision.Estado == EstadoRevisionNivelTec.Incompleta, revision)
                            : null),
                        Pendiente = pendienteNuevo ?? (!renovar && revision.Estado == EstadoRevisionNivelTec.Pendiente
                            && vigentes.Count == 1 && vigentes[0].Documento.Id == impedimento.Original.Documento.Id
                            ? ReferenciaDe(vigentes[0].Documento.Id) with { RevisionPendiente = revision }
                            : null),
                        Vencimiento = bloqueantes.Count == 0 ? null : valoracion.Vencimiento,
                        Veredicto = renovar || revision.Estado == EstadoRevisionNivelTec.Pendiente ? null
                            : new VeredictoRequerimientoTecDto(EstadoVeredictoTec.Rechazada, null, revision.FechaUtc,
                                impedimento.Original.Documento.Id, revision.Estado == EstadoRevisionNivelTec.Incompleta)
                    };
                }
                // La revisión de pago sigue las fechas del Tenant TCE. Solo ParaSubsanar exige
                // que el mismo original siga vigente y sea único en el Tenant TEC.
                var subsanacion = porNivel.Where(n => !n.Nivel.BloqueaAcceso
                        && n.Revision?.Estado is EstadoRevisionNivelTec.Rechazada or EstadoRevisionNivelTec.Incompleta)
                    .OrderByDescending(n => n.Revision!.FechaUtc).ThenBy(n => n.Nivel.RequisitoId)
                    .FirstOrDefault();
                var rechazado = subsanacion.Revision is { } pago
                    ? ParaSubsanar(subsanacion.Original.Documento.Id, pago.FechaUtc, pago.Estado == EstadoRevisionNivelTec.Incompleta, pago)
                    : null;
                var rechazoIndependiente = sustitutas.Length == 0 && vigentes is [{ Veredicto: { Estado: EstadoVeredictoTec.Rechazada } ajeno }]
                    ? VeredictoDe(ajeno) : null;
                var documental = DocumentalDe(vigencia, vigentes.Count, evidencia.Veredicto) with
                {
                    Revisiones = revisiones,
                    Renovacion = rechazado is null ? paraRenovar : rechazado with { EsRenovacion = true },
                    SubsanacionPago = subsanacion.Revision,
                    Rechazado = rechazoSustituta is not null ? rechazoNuevo : rechazado ?? rechazoNuevo,
                    RechazoSustituta = rechazoSustituta,
                    RechazoIndependiente = rechazoIndependiente,
                    Pendiente = pendienteNuevo
                };
                return bloqueantes.Count > 0 ? documental : documental with { Vencimiento = null };
            }

            if (vigentes.Count == 0)
                return null;

            var (documento, veredicto, _) = vigentes[0];
            return DocumentalDe(VigenciaDocumento.Rehidratar(documento.EstadoVigencia, documento.FechaVencimiento),
                vigentes.Count, veredicto) with
            {
                Rechazado = veredicto is { Estado: EstadoVeredictoTec.Rechazada }
                    ? ParaSubsanar(documento.Id, veredicto.FechaVeredictoUtc,
                        veredicto.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto, null)
                    : null,
                Pendiente = request.ConVeredictos && vigentes.Count == 1 && veredicto is null
                    ? ReferenciaDe(documento.Id)
                    : null
            };

            OriginalParaCorreccionTec? ParaSubsanar(Guid id, DateTime fecha, bool incompleto, RevisionNivelTecDto? revision)
            {
                if (vigentes.Count != 1 || vigentes[0].Documento.Id != id)
                    return null;
                return ReferenciaDe(id) with
                {
                    Rechazo = new(contrato, tipoTce, fecha, incompleto, revision)
                };
            }
        }

        Documental DocumentalDe(VigenciaDocumento vigencia, int cuantos, VeredictoTecDto? veredicto) =>
            new(
                CalculadoraEstadoDocumento.Calcular(vigencia, hoy, parametros.UmbralAmbarDias, parametros.UmbralRojoDias),
                vigencia.FechaVencimiento,
                cuantos,
                VeredictoDe(veredicto));

        static VeredictoRequerimientoTecDto? VeredictoDe(VeredictoTecDto? veredicto) =>
                veredicto is null
                    ? null
                    : new VeredictoRequerimientoTecDto(
                        veredicto.Estado,
                        veredicto.Estado == EstadoVeredictoTec.Rechazada ? veredicto.MotivoRechazo : null,
                        veredicto.FechaVeredictoUtc,
                        veredicto.DocumentoOrigenId,
                        EsIncompleto: veredicto.Estado == EstadoVeredictoTec.Rechazada
                            && veredicto.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto);

        // «Cubre N niveles»: un requerimiento por (contrato de acceso, tipo de documento del Tenant TCE, sujeto). Cada nivel
        // se filtra por sujeto antes de fusionar, para que un nivel que no se le pide no endurezca ni quite nada.
        var resultado = new List<RequerimientoTecDto>();
        foreach (var porTipo in requisitos.GroupBy(r => (r.ContratoAccesoId, r.TipoDocumentoId)))
        {
            var contrato = porTipo.Key.ContratoAccesoId;
            var tiposDelNombre = tiposPorNombre[porTipo.First().TipoDocumentoNombre];
            VeredictoTecDto? VeredictoSobre(Guid documentoId) =>
                veredictos.GetValueOrDefault((porTipo.Key.ContratoAccesoId, porTipo.Key.TipoDocumentoId, documentoId))?.Veredicto;

            // SePideA ya lo aplicó la lectura X-2 con el país de la Empresa contratista del contrato (sin país, se pide todo),
            // y el «No aplica» de la Empresa solo puede ser para todos, que la base ya quitó.
            var deEmpresa = porTipo.Where(r => string.Equals(r.Entidad, EntidadEmpresa, StringComparison.Ordinal)).ToList();
            if (deEmpresa.Count > 0 && empresaPropia is not null)
            {
                resultado.Add(Fila(deEmpresa, SujetoRequerimientoTec.Empresa, empresaPropia.Id, empresaPropia.RazonSocial,
                    empresaPropia.RazonSocial, Evaluar(deEmpresa, null, empresaPropia.Id), tiposDelNombre, request.ConVeredictos, VeredictoSobre));
            }

            var deTrabajador = porTipo.Where(r => string.Equals(r.Entidad, EntidadTrabajador, StringComparison.Ordinal)).ToList();
            if (deTrabajador.Count == 0)
                continue;

            foreach (var trabajadorId in trabajadoresPorContrato.GetValueOrDefault(contrato) ?? [])
            {
                var trabajador = trabajadoresPorId[trabajadorId];
                // La máscara de contratación es el único criterio para pedir algo a un Trabajador (#2338): un requisito
                // solo de Extranjero no se pide a un Trabajador por cuenta ajena. «Se pide a» no se lee en el Trabajador.
                // El Tenant TEC aplica la modalidad. Un requisito que aquí no se pide puede bloquear la aptitud en el Tenant TCE.
                // shortcut: el Tenant TCE exige todas las modalidades, revisar en el piloto o ante un caso real de ETT o Trabajador extranjero (B15b-8)
                // «No aplica» de ese Trabajador en el contrato (B-15b): el Tenant TCE no le exige ese nivel.
                var niveles = deTrabajador
                    .Where(r => ((TiposContratacion)r.TiposContratacion).Incluye(trabajador.TipoContratacion) && !r.NoAplicaA(trabajadorId))
                    .ToList();
                if (niveles.Count == 0)
                    continue;

                var empresa = trabajador.EmpresaId is { } id ? nombresEmpresa.GetValueOrDefault(id) ?? string.Empty : string.Empty;
                resultado.Add(Fila(niveles, SujetoRequerimientoTec.Trabajador, trabajadorId,
                    $"{trabajador.Nombre} {trabajador.Apellidos}".Trim(), empresa, Evaluar(niveles, trabajadorId, null), tiposDelNombre,
                    request.ConVeredictos, VeredictoSobre) with
                {
                    AsignacionConfirmada = request.ContratoDelPlanId.HasValue && confirmados.ContainsKey((contrato, trabajadorId)),
                    AsignacionId = request.ContratoDelPlanId.HasValue && confirmados.TryGetValue((contrato, trabajadorId), out var asignacionId)
                        ? asignacionId : null,
                });
            }
            // VehiculoOMaquina u otro valor: no hay sujeto asignado (D8), no sale.
        }

        if (request.AvisarSinPermiso && request.ConVeredictos && referencias is not null)
            referencias.Recordar(await currentUserService.ObtenerUsuarioActualIdAsync(), resultado);
        return resultado;
    }

    private static IEnumerable<VigenciaNivel> VigenciasDe(RequisitoTecDto nivel)
    {
        yield return new VigenciaNivel(Enum.Parse<ModoVigenciaRequisito>(nivel.ModoVigencia), nivel.VigenciaMeses);
        if (nivel.ModoVigenciaAdicional is { } adicional)
            yield return new VigenciaNivel(Enum.Parse<ModoVigenciaRequisito>(adicional), nivel.VigenciaMesesAdicional);
    }

    /// <summary>
    /// El requerimiento que fusiona los niveles de un tipo para un sujeto, sin rebajar nada (R-2): bloquea si bloquea uno
    /// (como <c>RequisitoEfectivo.BloqueaAcceso</c>), lleva todos los criterios y solo los equivalentes comunes a todos.
    /// </summary>
    private static RequerimientoTecDto Fila(
        IReadOnlyList<RequisitoTecDto> niveles, SujetoRequerimientoTec sujeto, Guid sujetoId, string sujetoNombre, string empresaNombre,
        Documental? documento, IEnumerable<TipoPropioParaRequerimientoTec> tiposDelNombre, bool conVeredictos,
        Func<Guid, VeredictoTecDto?> veredictoSobre)
    {
        var ordenados = niveles.OrderBy(n => OrdenDeCapa(n.CapaPlantilla)).ThenBy(n => n.RequisitoId).ToList();
        var primero = ordenados[0];
        // Sin veredictos el historial consulta la aplicabilidad del tipo, incluso con varios originales.
        var admiteGeneral = CriterioSubidaRequerimientoTec.AdmiteDocumentoGeneral(niveles.Select(n => n.AmbitoDocumento));
        var problemaDelTipo = admiteGeneral
            ? CriterioSubidaRequerimientoTec.ProblemaDelTipo(tiposDelNombre, primero.TipoDocumentoNombre, sujeto) : null;
        var tipoAdmitido = admiteGeneral && problemaDelTipo is null;
        var varios = conVeredictos && documento is { Cuantos: > 1 };
        var admiteSubida = tipoAdmitido && !varios && (documento?.RechazoSustituta is not { } sustituta
            || documento.Rechazado?.DocumentoId == sustituta.DocumentoOrigenId);
        var criterios = ordenados.Select(n => n.Criterio).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToList();
        var equivalentes = ordenados.Skip(1).Aggregate(
            (IEnumerable<string>)(primero.TiposEquivalentesNombres ?? []),
            (comunes, n) => comunes.Intersect(n.TiposEquivalentesNombres ?? [], StringComparer.Ordinal)).ToList();

        var fila = new RequerimientoTecDto(
            IdRequerimientoTec.De(primero.ContratoAccesoId, primero.TipoDocumentoId, sujeto, sujetoId),
            primero.ContratoAccesoId, primero.TipoDocumentoId, sujeto, sujetoId,
            primero.TenantTceNombre, primero.ClienteEmpresarialNombre, primero.CentroNombre, primero.TipoDocumentoNombre,
            criterios.Count == 0 ? null : string.Join(" · ", criterios),
            ordenados.Select(n => new NivelRequerimientoTecDto(n.RequisitoId, n.CapaPlantilla, n.AmbitoDocumento)
            {
                Revision = documento?.Revisiones?.GetValueOrDefault(n.RequisitoId)
            }).ToList(),
            ordenados.Any(n => n.BloqueaAcceso), empresaNombre, sujetoNombre,
            documento switch
            {
                { RequiereRenovacion: true } => EstadoRequerimientoTecSinVeredicto.PendienteDeSubir,
                { Cuantos: > 0 } => EstadoRequerimientoTecSinVeredicto.PendienteDeValidar,
                null when primero.TratamientoReingreso == TratamientoRequisitosReingreso.Rechazar =>
                    EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso,
                _ => EstadoRequerimientoTecSinVeredicto.PendienteDeSubir,
            },
            documento?.Estado, documento?.Vencimiento, documento?.Cuantos ?? 0,
            tiposDelNombre.Any(t => t.SoloConclusionAptitud), equivalentes, documento?.Veredicto)
        {
            AdmiteSubida = admiteSubida,
            ProblemaTipoPropio = problemaDelTipo,
            BloqueadoPorVariosOriginales = tipoAdmitido && varios,
            BloqueadoPorSustitutaRechazada = tipoAdmitido && !varios && !admiteSubida && documento?.RechazoSustituta is not null,
            RequiereRenovacion = documento?.RequiereRenovacion == true,
            SubsanacionPago = documento?.SubsanacionPago,
            OriginalParaRenovacion = admiteSubida ? documento?.Renovacion : null,
            CentroDelContratoId = primero.CentroId,
            TratamientoReingreso = primero.TratamientoReingreso,
            ReingresoEnUtc = primero.ReingresoEnUtc,
            PendienteDeValidacion = admiteSubida ? documento?.Pendiente : null,
            OriginalRechazado = admiteSubida ? documento?.Rechazado : null,
            RechazoSustituta = documento?.RechazoSustituta,
            RechazoIndependiente = documento?.RechazoIndependiente,
        };
        if (fila.OriginalSustituible is { } original)
            fila = fila with { DecisionDelOriginal = DecisionObservadaTec.De(veredictoSobre(original.DocumentoId), niveles.Select(n => n.RequisitoId)) };
        return conVeredictos && fila.AdmiteSubida && fila.SustituiriaOtroOriginal
            ? fila with { AdmiteSubida = false, OtroOriginalVigente = true } : fila;
    }

    /// <summary>
    /// El orden de <c>ResolucionRequisitosPorCapas</c>: las capas de plantilla por <see cref="TipoPlantillaRequisitos"/> y, después,
    /// los niveles incluidos en el contrato y cualquier capa que no se conozca.
    /// </summary>
    private static int OrdenDeCapa(string capa) =>
        Enum.TryParse<TipoPlantillaRequisitos>(capa, ignoreCase: false, out var tipo) && Enum.IsDefined(tipo) ? (int)tipo : int.MaxValue;

    private sealed record Documental(EstadoDocumento Estado, DateOnly? Vencimiento, int Cuantos, VeredictoRequerimientoTecDto? Veredicto)
    {
        public VeredictoRequerimientoTecDto? RechazoSustituta { get; init; }
        public VeredictoRequerimientoTecDto? RechazoIndependiente { get; init; }
        public OriginalParaCorreccionTec? Pendiente { get; init; }
        public OriginalParaCorreccionTec? Rechazado { get; init; }
        public OriginalParaCorreccionTec? Renovacion { get; init; }
        public RevisionNivelTecDto? SubsanacionPago { get; init; }
        public bool RequiereRenovacion { get; init; }
        public IReadOnlyDictionary<Guid, RevisionNivelTecDto>? Revisiones { get; init; }
    }
}

