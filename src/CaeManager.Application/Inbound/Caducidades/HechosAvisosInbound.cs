using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Caducidades;

public sealed record CentroDeAvisosInbound(Guid CentroId, Guid ClienteEmpresarialId);

public static class HechosAvisosInbound
{
    private static Guid TenantTceDeProceso()
    {
        if (AmbitoActorAuditoria.TipoActorActual != TipoActor.Sistema
            || AmbitoTenantExplicito.TenantIdActual is not { } id || id == Guid.Empty)
            throw new InvalidOperationException("La lectura requiere el Actor Sistema y un Tenant TCE explícito.");
        return id;
    }

    // La FK del contrato incluye el Cliente empresarial del Centro. Se conserva el mismo
    // universo de Clientes empresariales que para la cartera universal del papel de origen.
    public static IQueryable<ContratoAcceso> ContratosVigentes<TContexto>(TContexto datos, Guid tenantId, DateOnly hoy)
        where TContexto : IContratosAccesoQueryContext, IEmpresasQueryContext
    {
        var clientes = datos.ClientesEmpresarialesParaPlantillas().Select(e => e.Id);
        var vigentes = datos.CentrosVigentes;
        return datos.ContratosAcceso.AsNoTracking().Where(ContratoAcceso.EstaVigenteEn(hoy))
            .Where(c => c.TenantId == tenantId && c.Estado == EstadoContratoAcceso.Activo && vigentes.Contains(c.CentroId)
                && clientes.Contains(c.ClienteEmpresarialId));
    }

    public static Task<List<CentroDeAvisosInbound>> CentrosAsync<TContexto>(
        TContexto datos, DateOnly hoy, CancellationToken cancellationToken)
        where TContexto : IContratosAccesoQueryContext, IEmpresasQueryContext =>
        ContratosVigentes(datos, TenantTceDeProceso(), hoy)
            .Select(c => new { c.CentroId, c.ClienteEmpresarialId }).Distinct().OrderBy(c => c.CentroId)
            .Select(c => new CentroDeAvisosInbound(c.CentroId, c.ClienteEmpresarialId)).ToListAsync(cancellationToken);

    public static Task<List<HechoParaAvisoInbound>> LeerAsync<TContexto>(
        TContexto datos, CentroDeAvisosInbound centro, DateTime ahoraUtc, CancellationToken cancellationToken,
        Action<int>? contarSubidasAmbiguas = null, Action<int>? contarSinTipo = null,
        Action<int>? contarSinFechaTipo = null)
        where TContexto : IContratosAccesoQueryContext, IEvidenciasInboundQueryContext, IVeredictosInboundQueryContext,
            IPendientesValidacionInboundQueryContext, IPlantillasRequisitosQueryContext, ITiposDocumentoQueryContext,
            IAuditoriaQueryContext =>
        LeerAsync(datos, TenantTceDeProceso(), centro, ahoraUtc, cancellationToken, contarSubidasAmbiguas, contarSinTipo, contarSinFechaTipo);

    public static async Task<List<HechoParaAvisoInbound>> LeerAsync<TContexto>(
        TContexto datos, Guid tenantId, CentroDeAvisosInbound centro, DateTime ahoraUtc, CancellationToken cancellationToken,
        Action<int>? contarSubidasAmbiguas = null, Action<int>? contarSinTipo = null,
        Action<int>? contarSinFechaTipo = null)
        where TContexto : IContratosAccesoQueryContext, IEvidenciasInboundQueryContext, IVeredictosInboundQueryContext,
            IPendientesValidacionInboundQueryContext, IPlantillasRequisitosQueryContext, ITiposDocumentoQueryContext,
            IAuditoriaQueryContext
    {
        var evaluar = await PrepararAsync(datos, tenantId, [centro], ahoraUtc, cancellationToken,
            contarSubidasAmbiguas, contarSinTipo, contarSinFechaTipo);
        return evaluar(centro.CentroId);
    }

    // Una entrada vacía acredita una lectura sin hechos. La ausencia de la clave indica un fallo de valoración.
    public static async Task<Dictionary<Guid, List<HechoParaAvisoInbound>>> LeerLoteAsync<TContexto>(
        TContexto datos, Guid tenantId, IReadOnlyList<CentroDeAvisosInbound> centros, DateTime ahoraUtc,
        CancellationToken cancellationToken)
        where TContexto : IContratosAccesoQueryContext, IEvidenciasInboundQueryContext, IVeredictosInboundQueryContext,
            IPendientesValidacionInboundQueryContext, IPlantillasRequisitosQueryContext, ITiposDocumentoQueryContext,
            IAuditoriaQueryContext
    {
        var evaluar = await PrepararAsync(datos, tenantId, centros, ahoraUtc, cancellationToken);
        var porCentro = new Dictionary<Guid, List<HechoParaAvisoInbound>>();
        foreach (var centro in centros)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                porCentro[centro.CentroId] = evaluar(centro.CentroId);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Se descartan también los hechos ya calculados de este Centro de Trabajo.
                continue;
            }
        }
        return porCentro;
    }

    private static async Task<Func<Guid, List<HechoParaAvisoInbound>>> PrepararAsync<TContexto>(
        TContexto datos, Guid tenantId, IReadOnlyList<CentroDeAvisosInbound> centros, DateTime ahoraUtc,
        CancellationToken cancellationToken, Action<int>? contarSubidasAmbiguas = null,
        Action<int>? contarSinTipo = null, Action<int>? contarSinFechaTipo = null)
        where TContexto : IContratosAccesoQueryContext, IEvidenciasInboundQueryContext, IVeredictosInboundQueryContext,
            IPendientesValidacionInboundQueryContext, IPlantillasRequisitosQueryContext, ITiposDocumentoQueryContext,
            IAuditoriaQueryContext
    {
        var hoy = DiaDeNegocio.De(ahoraUtc);
        var clientesPorCentro = centros.ToDictionary(c => c.CentroId, c => c.ClienteEmpresarialId);
        var centroIds = clientesPorCentro.Keys.ToArray();
        var contratos = await ValoradorRequisitoInbound.ContratosDelLoteQueCuentanAsync(
            datos.ContratosAcceso.Where(c => c.TenantId == tenantId && centroIds.Contains(c.CentroId)), hoy, cancellationToken);
        contratos.RemoveAll(c => c.ClienteEmpresarialId != clientesPorCentro[c.CentroId]);
        if (contratos.Count == 0)
            return _ => [];
        var ids = contratos.Select(c => c.Id).ToArray();
        var evidencias = await datos.EvidenciasInbound.AsNoTracking()
            .Where(e => ids.Contains(e.ContratoAccesoId) && e.TrabajadorOrigenId == null)
            .ToListAsync(cancellationToken);
        // Leer las fechas de decisión tras las evidencias incluye el veredicto de cada materialización ya visible.
        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(datos, datos, datos, null, contratos, hoy,
            ignorarInicioDelContrato: false, cancellationToken, evidenciasDelLote: evidencias);
        var rechazadas = evidencias.Where(EvidenciasInboundProyeccion.EstaRechazada).Select(e => e.Id).ToArray();
        var veredictos = await datos.VeredictosInbound.AsNoTracking()
            .Where(v => v.EvidenciaId != null && rechazadas.Contains(v.EvidenciaId.Value)
                && v.Estado == EstadoVeredictoInbound.Materializado && v.MaterializadoEnUtc <= ahoraUtc)
            .ToListAsync(cancellationToken);
        var pendientes = await PendientesSinVeredicto.AlCorte(datos.PendientesValidacionInbound.AsNoTracking(),
                datos.ContratosAcceso, datos.EvidenciasInbound, datos.VeredictosInbound, ahoraUtc)
            .Where(p => ids.Contains(p.ContratoAccesoId) && p.TrabajadorOrigenId == null)
            .ToListAsync(cancellationToken);

        var sinTipo = pendientes.RemoveAll(p => p.TipoDocumentoId is null);
        if (sinTipo > 0)
            contarSinTipo?.Invoke(sinTipo);

        // Al indexar con tipo ya conocido basta la entrada. Para una correspondencia posterior
        // solo se proyectan el identificador de entrada y la fecha del último cambio de tipo.
        var entradas = pendientes.Select(p => p.Id).ToArray();
        var fechasTipo = new Dictionary<Guid, DateTime?>();
        if (entradas.Length > 0)
        {
            fechasTipo = await datos.RegistrosAuditoria.AsNoTracking()
                .Where(r => r.TenantId == tenantId && r.EntidadTipo == nameof(PendienteValidacionInbound)
                    && entradas.Contains(r.EntidadId) && r.DatosDespues != null
                    && ((r.Accion == "Modificado" && r.DatosDespues.Contains("\"TipoDocumentoId\""))
                        || (r.Accion == "Creado" && r.DatosDespues.Contains("\"TipoDocumentoId\":null"))))
                .GroupBy(r => r.EntidadId)
                .Select(g => new { Id = g.Key, Fecha = g.Max(r => r.Accion == "Modificado" ? r.FechaUtc : (DateTime?)null) })
                .ToDictionaryAsync(c => c.Id, c => c.Fecha, cancellationToken);
            // Si consta que entró sin tipo, la fecha de entrada no acredita la correspondencia.
            contarSinFechaTipo?.Invoke(fechasTipo.Values.Count(fecha => fecha is null));
        }

        var contratosPorCentro = contratos.ToLookup(c => c.CentroId);
        var porOrigen = evidencias.ToLookup(e => (e.ContratoAccesoId, e.TenantOrigenId));
        var pendientesPorContrato = pendientes.ToLookup(p => p.ContratoAccesoId);
        var veredictosPorContrato = veredictos.ToLookup(v => v.ContratoAccesoId);
        return Evaluar;

        List<HechoParaAvisoInbound> Evaluar(Guid centroId)
        {
            var hechos = new List<HechoParaAvisoInbound>();
            foreach (var contrato in contratosPorCentro[centroId])
            {
                cancellationToken.ThrowIfCancellationRequested();
                // B-21 tiene por origen el Tenant TEC del contrato. Una Participación retirada no
                // vuelve ambigua la actual, que aplicará su propio corte de reingreso.
                var destinataria = contrato.TenantContratistaId is { } tenantTec
                    ? contrato.ParticipacionVigenteDe(tenantTec, hoy) : null;
                var subidas = pendientesPorContrato[contrato.Id].ToList();
                var ambiguas = subidas.RemoveAll(p => destinataria is null
                    || contrato.Participaciones.Count > 1 && p.SubidoEnUtc is null);
                if (ambiguas != 0)
                    contarSubidasAmbiguas?.Invoke(ambiguas);
                var decisiones = veredictosPorContrato[contrato.Id].ToList();
                var requisitos = exigencias.De(contrato, EntidadRequisito.Empresa, null);
                foreach (var participacion in contrato.Participaciones)
                {
                    if (participacion.TenantContratistaId is not { } origen
                        || contrato.ParticipacionVigenteDe(origen, hoy)?.Id != participacion.Id)
                        continue;

                    var propias = porOrigen[(contrato.Id, origen)].ToList();
                    foreach (var requisito in requisitos)
                    {
                        if (exigencias.Tipo(requisito.TipoDocumentoId) is null)
                            continue;
                        hechos.AddRange(DeRequisito(centroId, contrato.Id, participacion, requisito,
                            propias, participacion.Id == destinataria?.Id ? subidas : [], decisiones, ahoraUtc, fechasTipo));
                    }
                }
            }
            return hechos;
        }
    }

    internal static IEnumerable<HechoParaAvisoInbound> DeRequisito(
        Guid centroId, Guid contratoId, ParticipacionContratoAcceso participacion, RequisitoExigido requisito,
        IReadOnlyList<EvidenciaInbound> evidencias, IReadOnlyList<PendienteValidacionInbound> pendientes,
        IReadOnlyList<VeredictoInbound> veredictos, DateTime ahoraUtc,
        IReadOnlyDictionary<Guid, DateTime?>? fechasTipo = null)
    {
        if (requisito.NoAplica || requisito.SoloBloqueoRevelaSalud || requisito.Niveles.Any(n => n.RevelaSalud))
            yield break;

        var hoy = DiaDeNegocio.De(ahoraUtc);
        var tipos = requisito.Niveles.SelectMany(n => n.Tipos).ToHashSet();
        var propias = evidencias.Where(e => e.TrabajadorOrigenId is null && tipos.Contains(e.TipoDocumentoId))
            .OrderByDescending(e => e.ValidadaEnUtc).ThenBy(e => e.Id).ToList();
        if (propias.Any(e => e.SoloConclusionAptitud || e.ValidadaEnUtc > ahoraUtc || e.RechazadaEnUtc > ahoraUtc))
            yield break;

        Guid Clave(Guid fuente, EstadoParaAvisoInbound estado, DateTime instanteUtc, DateOnly desde,
            DateOnly? vence = null, DateOnly? hasta = null)
        {
            var valor = FormattableString.Invariant(
                $"{contratoId:N}/{participacion.Id:N}/{requisito.TipoDocumentoId:N}/{fuente:N}/{(int)estado}/{instanteUtc.Ticks}/{desde.DayNumber}/{vence?.DayNumber}/{hasta?.DayNumber}");
            return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(valor)).AsSpan(0, 16));
        }

        propias.RemoveAll(e => !participacion.AdmiteSubida(e.SubidoEnUtc));
        SustitucionesInbound.RetirarAnteriores(propias);

        var hayPendiente = false;
        foreach (var subida in pendientes.Where(p => p.TrabajadorOrigenId is null && p.EstaPendiente
            && p.TipoDocumentoId is { } tipo && tipos.Contains(tipo) && p.IndexadoEnUtc <= ahoraUtc
            && participacion.AdmiteSubida(p.SubidoEnUtc)))
        {
            hayPendiente = true;
            var instante = subida.IndexadoEnUtc;
            if (fechasTipo is not null && fechasTipo.TryGetValue(subida.Id, out var correspondencia))
            {
                if (correspondencia is null)
                    continue;
                if (correspondencia.Value > instante)
                    instante = correspondencia.Value;
            }
            if (instante > ahoraUtc)
                continue;
            var entrada = DiaDeNegocio.De(instante);
            const EstadoParaAvisoInbound pendiente = EstadoParaAvisoInbound.PendienteDeValidar;
            yield return new(Clave(subida.Id, pendiente, instante, entrada), pendiente, entrada, false, CentroId: centroId);
        }

        // Una revisión interna que bastaría para cubrir los niveles pendientes no requiere otra subida.
        if (requisito.Niveles.Any(n => n.Revalidaciones is not null))
        {
            var valorado = ValoradorRequisitoInbound.Evaluar([requisito], propias, hoy,
                SujetoDelRequisitoInbound.EmpresaContratista, participacion: participacion).Single();
            if (valorado.HayRevalidacionPendiente && valorado.TiposPorNivelBloqueado.Count == 0)
                yield break;
        }

        // Una renovación o una nueva subida deja sin efecto el rechazo anterior. Sin una fecha
        // acreditada de entrada en «Pendiente de subir» no se infiere esa fecha del inicio del contrato.
        var ultima = propias.OrderByDescending(e => EvidenciasInboundProyeccion.EstaRechazada(e)
            ? e.RechazadaEnUtc : e.ValidadaEnUtc).FirstOrDefault();
        if (!hayPendiente && ultima is not null && EvidenciasInboundProyeccion.EstaRechazada(ultima))
        {
            var rechazo = veredictos.Where(v => v.EvidenciaId == ultima.Id && v.ContratoAccesoId == contratoId
                && v.DocumentoOrigenId == ultima.DocumentoOrigenId && v.TenantOrigenId == ultima.TenantOrigenId
                && v.TipoDocumentoId == ultima.TipoDocumentoId && v.Tipo == TipoVeredictoInbound.Rechazado
                && v.Estado == EstadoVeredictoInbound.Materializado && v.MaterializadoEnUtc <= ahoraUtc
                && v.CausaRechazo == ultima.CausaRechazo).OrderByDescending(v => v.MaterializadoEnUtc).FirstOrDefault();
            if (rechazo?.MaterializadoEnUtc is { } instante)
            {
                var dia = DiaDeNegocio.De(instante);
                var fallo = rechazo.CausaRechazo == CausaRechazoEvidenciaInbound.Incompleto
                    ? EstadoParaAvisoInbound.Incompleto : EstadoParaAvisoInbound.Rechazado;
                yield return new(Clave(rechazo.Id, fallo, instante, dia), fallo, dia, false,
                    Veredicto: rechazo.Estado, CentroId: centroId);
            }
        }

        // Mismo desempate que el valorador, conservando la evidencia que fija el vencimiento.
        var niveles = new List<(EvidenciaInbound Evidencia, ResultadoRequisito Resultado, int Tolerancia)>();
        foreach (var nivel in requisito.Niveles)
        {
            var candidatas = propias.Where(e => nivel.Tipos.Contains(e.TipoDocumentoId)
                && EvidenciasInboundProyeccion.EstaAceptada(e)
                && !nivel.AceptadaAntesDePedirla(e)
                && nivel.Restriccion(e, participacion.Id) == RestriccionCobertura.Ninguna).ToList();
            if (candidatas.Count == 0)
                yield break;
            int Tolerancia(EvidenciaInbound e) => nivel.TiposSinTolerancia.Contains(e.TipoDocumentoId) ? 0 : nivel.ToleranciaDias;
            var mejor = ValoradorRequisitoInbound.MejorEvidencia(candidatas, e =>
                ValoradorRequisitoInbound.ValorarVigencias(nivel.Vigencias, Tolerancia(e), e.FechaEmision, e.FechaVencimiento, hoy));
            niveles.Add((mejor.Evidencia, mejor.Resultado, Tolerancia(mejor.Evidencia)));
        }

        var (evidencia, resultado, tolerancia) = ValoradorRequisitoInbound.PeorNivel(niveles, n => n.Resultado);
        if (resultado.Vencimiento is not { } vence)
            yield break;
        var estado = resultado.Estado switch
        {
            EstadoAptitudInbound.Apto => EstadoParaAvisoInbound.Vigente,
            EstadoAptitudInbound.EnTolerancia => EstadoParaAvisoInbound.EnTolerancia,
            _ => EstadoParaAvisoInbound.Vencido,
        };
        // La identidad es la de la validación original. Solo cambia la fecha de entrada en estado.
        var validacion = DiaDeNegocio.De(evidencia.ValidadaEnUtc);
        var clave = Clave(evidencia.Id, EstadoParaAvisoInbound.Vigente, evidencia.ValidadaEnUtc, validacion, vence);
        var desde = validacion;
        if (estado != EstadoParaAvisoInbound.Vigente)
        {
            var entrada = vence.AddDays(estado == EstadoParaAvisoInbound.EnTolerancia ? 1 : tolerancia + 1);
            if (entrada > desde)
                desde = entrada;
        }
        DateOnly? hasta = estado == EstadoParaAvisoInbound.EnTolerancia ? vence.AddDays(tolerancia) : null;
        yield return new(clave, estado, desde, false, vence, hasta, CentroId: centroId) { DiaValidacion = validacion };
    }
}
