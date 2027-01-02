using CaeManager.Application.Auditoria;
using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Dashboard;

internal sealed record CentroMedido(Guid Id, Guid ClienteEmpresarialId, string Nombre, VidaDeRegistro Vida, ViaAltaCentro? ViaAlta)
{
    // Sin vía registrada se aplica la regla de Outbound, incluso si ambas Empresas coinciden.
    internal bool EntraEnLiquidacion => ViaAlta != ViaAltaCentro.PropioInbound;
}

internal static class AltasDeCentro
{
    internal static async Task<ActividadDeCentros> LeerActividadAsync(
        IAuditoriaQueryContext? auditoria, Guid tenantId, IEnumerable<CentroMedido> centros,
        DateTime desde, DateTime hasta, IHistorialAltasCentro? historialAltas, CancellationToken ct)
    {
        var inicio = desde < CorteDeMesDeNegocio.InicioAltasConActividadUtc
            ? CorteDeMesDeNegocio.InicioAltasConActividadUtc : desde;
        if (auditoria is null || inicio >= hasta)
            return new ActividadDeCentros([]);

        var elegibles = centros.Where(c => c.EntraEnLiquidacion && c.Vida.CreadoEnUtc >= CorteDeMesDeNegocio.InicioAltasConActividadUtc
            && c.Vida.CreadoEnUtc < hasta).ToList();
        var ultimoMes = CorteDeMesDeNegocio.MesDe(hasta.AddTicks(-1));
        var inicioUltimo = CorteDeMesDeNegocio.InicioEnUtc(ultimoMes.Anyo, ultimoMes.Mes);
        var anteriores = elegibles.Where(c => c.Vida.CreadoEnUtc < inicioUltimo).Select(c => c.Id).ToArray();
        var restaurados = new HashSet<Guid>();
        var actos = new List<ActoCentro>();
        if (anteriores.Length > 0)
        {
            // Una baja también modifica EstaEliminado. Distinguir las restauraciones antes de leer fotos.
            var cambios = auditoria.RegistrosAuditoria
                .Where(r => r.TenantId == tenantId && r.EntidadTipo == "Centro" && anteriores.Contains(r.EntidadId)
                    && r.FechaUtc >= inicio && r.FechaUtc < hasta && r.DatosAntes != null
                    && r.DatosDespues != null && r.DatosDespues.Contains("EstaEliminado"))
                .Select(r => new ActoAuditado(r.EntidadTipo, r.EntidadId, r.FechaUtc, false, r.DatosDespues));
            var auditadas = new HashSet<(Guid, DateTime)>();
            await foreach (var cambio in cambios.AsAsyncEnumerable().WithCancellation(ct))
                if (ActividadDeCentros.Extraer(cambio).Tipo == "Restauracion")
                {
                    restaurados.Add(cambio.Id);
                    auditadas.Add((cambio.Id, cambio.FechaUtc));
                }

            // Tras la purga la foto reabierta puede ser el único rastro de una restauración.
            // Conservar su fecha sin sustituir el cálculo en vivo cuando aún hay auditoría.
            if (historialAltas is not null)
            {
                var cobros = await historialAltas.LeerCobrosReabiertosAsync(CorteDeMesDeNegocio.MesDe(inicio),
                    ultimoMes, elegibles.Select(c => c.ClienteEmpresarialId).ToHashSet(), ct);
                foreach (var restauracion in RestauracionesSinAuditoria(cobros, elegibles, auditadas))
                {
                    restaurados.Add(restauracion.Id);
                    actos.Add(restauracion);
                }
            }
        }
        var candidatos = elegibles.Where(c => c.Vida.CreadoEnUtc >= inicio || restaurados.Contains(c.Id)).ToList();
        if (candidatos.Count == 0)
            return new ActividadDeCentros([]);

        // Al reabrir el mes de creación también puede haber un cobro posterior por restauración.
        // La foto de ese mes sigue cerrada y manda aunque ahora haya más actividad o se haya purgado.
        var primero = CorteDeMesDeNegocio.MesDe(candidatos.Min(c => c.Vida.CreadoEnUtc));
        var cierres = historialAltas is null ? new CierresDeAltas()
            : new CierresDeAltas(await historialAltas.LeerAsync(primero,
                candidatos.Select(c => c.ClienteEmpresarialId).ToHashSet(), ct));
        var inicioSolicitado = inicio;
        if (restaurados.Count != 0)
        {
            // Si el cierre está pendiente o reabierto, reconstruir también esos meses en la misma lectura.
            var mes = new DateOnly(primero.Anyo, primero.Mes, 1);
            while (CorteDeMesDeNegocio.InicioEnUtc(mes.Year, mes.Month) < inicio && cierres.Cerrado(mes.Year, mes.Month))
                mes = mes.AddMonths(1);
            var pendiente = CorteDeMesDeNegocio.InicioEnUtc(mes.Year, mes.Month);
            if (pendiente < inicio) inicio = pendiente;
        }

        // En el caso habitual no hay bajas. Buscar también la baja de una ficha restaurada después del
        // corte antes de descartar la ventana. Solo si hay alguna se necesita el historial de actividad.
        var ids = candidatos.Select(c => c.Id).ToArray();
        // En una baja por lote, EliminadoEnUtc puede ser del mes anterior al guardado.
        // Fuera de la ventana solo interesan las bajas de estos Centros de Trabajo.
        var registros = auditoria.RegistrosAuditoria
            .Where(r => r.TenantId == tenantId && r.FechaUtc >= inicio
                && (r.FechaUtc < hasta || (r.EntidadTipo == "Centro" && ids.Contains(r.EntidadId)
                    && r.DatosAntes != null && r.DatosDespues != null && r.DatosDespues.Contains("EliminadoEnUtc"))));
        if (restaurados.Count == 0 && !candidatos.Any(c => c.Vida.EstaEliminado || c.Vida.EliminadoEnUtc.HasValue)
            && !await registros.AnyAsync(r => r.EntidadTipo == "Centro" && ids.Contains(r.EntidadId)
                && r.DatosAntes != null && r.DatosDespues != null && r.DatosDespues.Contains("EliminadoEnUtc"), ct))
            return new ActividadDeCentros([], cierres: cierres);

        // La actividad se limita a la ventana. Las cabeceras que la identifican pueden ser anteriores.
        var tipos = ActividadDeCentros.Tipos;
        var filas = registros
            .Where(r => tipos.Contains(r.EntidadTipo)
                && (r.EntidadTipo != "Centro" || ids.Contains(r.EntidadId))
                && (r.EntidadTipo == "Mensaje"
                    ? r.Accion == RegistroAuditoria.AccionExportacion || r.Accion == RegistroAuditoria.AccionSalidaAceptada
                        || r.Accion == RegistroAuditoria.AccionSalidaSinConfirmar
                    : r.Accion == "Creado"
                        || (r.EntidadTipo == "RegistroAcceso" && (r.Accion == RegistroAuditoria.AccionEntradaRegistrada
                            || r.Accion == RegistroAuditoria.AccionSalidaRegistrada))
                        || (r.DatosAntes != null && r.DatosDespues != null && (r.EntidadTipo == "Centro"
                            || r.EntidadTipo == "AcreditacionDocumentoPlataforma" || r.EntidadTipo == "Documento"
                            || r.EntidadTipo == "EnvioReclamacion"))))
            .Select(r => new ActoAuditado(r.EntidadTipo, r.EntidadId, r.FechaUtc, r.DatosAntes == null, r.DatosDespues));
        await foreach (var fila in filas.AsAsyncEnumerable().WithCancellation(ct))
        {
            var acto = ActividadDeCentros.Extraer(fila);
            if (acto.Tipo != "Ignorar")
                actos.Add(acto);
        }
        // Al ampliar la ventana también hay que recuperar los cobros de los meses reabiertos
        // anteriores. Una restauración con auditoría se sigue valorando por sus actos reales.
        if (inicio < inicioSolicitado && historialAltas is not null)
        {
            var cobros = await historialAltas.LeerCobrosReabiertosAsync(CorteDeMesDeNegocio.MesDe(inicio),
                CorteDeMesDeNegocio.MesDe(inicioSolicitado.AddTicks(-1)),
                candidatos.Select(c => c.ClienteEmpresarialId).ToHashSet(), ct);
            var auditadas = actos.Where(a => a.Tipo == "Restauracion").Select(a => (a.Id, a.FechaUtc)).ToHashSet();
            actos.AddRange(RestauracionesSinAuditoria(cobros, candidatos, auditadas));
        }
        await CompletarReferenciasAsync(auditoria, tenantId, inicio, actos, ct);
        await CompletarEnviosAsync(auditoria, tenantId, hasta, actos, ct);
        return new ActividadDeCentros(actos, cierres);
    }

    private static IEnumerable<ActoCentro> RestauracionesSinAuditoria(
        IReadOnlyList<AltaCentroDelMes> cobros, IEnumerable<CentroMedido> elegibles, IReadOnlySet<(Guid, DateTime)> auditadas)
    {
        if (cobros.Count == 0) yield break;
        var porId = elegibles.ToDictionary(c => c.Id);
        foreach (var cobro in cobros)
        {
            if (cobro.CentroId is not { } id || !porId.TryGetValue(id, out var centro)
                || centro.ClienteEmpresarialId != cobro.ClienteEmpresarialId || auditadas.Contains((id, cobro.AltaUtc)))
                continue;
            var creacion = centro.Vida.CreadoEnUtc;
            if (creacion < cobro.AltaUtc && CorteDeMesDeNegocio.MesDe(creacion) != CorteDeMesDeNegocio.MesDe(cobro.AltaUtc))
                yield return new ActoCentro("RestauracionEnFoto", id, cobro.AltaUtc);
        }
    }

    private static async Task CompletarEnviosAsync(
        IAuditoriaQueryContext auditoria, Guid tenantId, DateTime hasta, List<ActoCentro> actos, CancellationToken ct)
    {
        // La primera entrega y el enlace pueden guardarse después del corte. Consultar
        // solo esos envíos sin trasladar la actividad del mes siguiente al que se mide.
        var salidas = actos.Where(a => a.Tipo is "EntregaSmtp" or "SalidaBuzon").Select(a => a.Id).ToHashSet();
        var sinEntrega = actos.Where(a => a.Tipo == "EnvioCreado" && !salidas.Contains(a.Id))
            .Select(a => a.Id).ToHashSet();
        var pendientes = salidas.Except(actos.Where(a => a.Tipo == "EnvioEnlazado").Select(a => a.Id))
            .Concat(sinEntrega).ToArray();
        if (pendientes.Length != 0)
        {
            var cambios = auditoria.RegistrosAuditoria
                .Where(r => r.TenantId == tenantId && r.EntidadTipo == "EnvioReclamacion" && pendientes.Contains(r.EntidadId)
                    && r.FechaUtc >= hasta && r.DatosDespues != null
                    && (r.DatosDespues.Contains("ReclamacionDocumentalId") || r.DatosDespues.Contains("_entregados")))
                .Select(r => new ActoAuditado(r.EntidadTipo, r.EntidadId, r.FechaUtc, false, r.DatosDespues));
            await foreach (var cambio in cambios.AsAsyncEnumerable().WithCancellation(ct))
            {
                var acto = ActividadDeCentros.Extraer(cambio);
                if (acto.Tipo == "EnvioEnlazado")
                    actos.Add(acto);
                else if (acto.Tipo == "EntregaSmtp" && sinEntrega.Remove(acto.Id))
                    actos.Add(acto with { Tipo = "EntregaPosterior" });
            }
        }

        // Leer solo la identidad de las cabeceras que resuelven esas salidas.
        var faltan = actos.Where(a => a.Tipo == "EnvioEnlazado" && a.Referencia.HasValue)
            .Select(a => a.Referencia!.Value).Except(actos.Where(a => a.Tipo is "Reclamacion" or "ReclamacionEnCentro")
                .Select(a => a.Id)).ToArray();
        if (faltan.Length == 0) return;

        var cabeceras = auditoria.RegistrosAuditoria
            .Where(r => r.TenantId == tenantId && r.Accion == "Creado" && r.FechaUtc >= hasta
                && r.EntidadTipo == "ReclamacionDocumental" && faltan.Contains(r.EntidadId))
            .Select(r => new ActoAuditado(r.EntidadTipo, r.EntidadId, r.FechaUtc, true, r.DatosDespues));
        await foreach (var cabecera in cabeceras.AsAsyncEnumerable().WithCancellation(ct))
        {
            var acto = ActividadDeCentros.Extraer(cabecera);
            if (acto.Tipo is "Reclamacion" or "ReclamacionEnCentro")
                actos.Add(acto);
        }
    }

    private static async Task CompletarReferenciasAsync(
        IAuditoriaQueryContext auditoria, Guid tenantId, DateTime inicio, List<ActoCentro> actos, CancellationToken ct)
    {
        var anteriores = auditoria.RegistrosAuditoria
            .Where(r => r.TenantId == tenantId && r.FechaUtc < inicio && r.Accion == "Creado");
        var gestiones = actos.Where(a => a.Tipo == "GestionDeCanal").ToList();
        var pendientes = gestiones.Where(a => a.Referencia is null).Select(a => a.Id)
            .Except(actos.Where(a => a.Tipo == "CanalDeAcreditacion").Select(a => a.Id)).ToArray();
        if (pendientes.Length > 0)
        {
            var altas = await anteriores
                .Where(r => r.EntidadTipo == "AcreditacionDocumentoPlataforma" && pendientes.Contains(r.EntidadId))
                .Select(r => new ActoAuditado(r.EntidadTipo, r.EntidadId, r.FechaUtc, true, r.DatosDespues))
                .ToListAsync(ct);
            foreach (var alta in altas)
            {
                var acto = ActividadDeCentros.Extraer(alta);
                if (acto.Referencia.HasValue)
                    actos.Add(acto with { Tipo = "CanalDeAcreditacion" });
            }
        }

        Guid[] SinCabecera(IEnumerable<ActoCentro> referencias, string tipo) =>
            referencias.Where(a => a.Referencia.HasValue).Select(a => a.Referencia!.Value)
                .Except(actos.Where(a => a.Tipo == tipo).Select(a => a.Id)).ToArray();

        var proyectos = SinCabecera(actos.Where(a => a.Tipo == "EnProyecto"), "Proyecto");
        var canales = SinCabecera(actos.Where(a => a.Tipo is "CanalDeAcreditacion" or "GestionDeCanal"), "CanalGestionDocumental");
        if (proyectos.Length == 0 && canales.Length == 0) return;

        var cabeceras = await anteriores
            .Where(r => (r.EntidadTipo == "Proyecto" && proyectos.Contains(r.EntidadId))
                || (r.EntidadTipo == "CanalGestionDocumental" && canales.Contains(r.EntidadId)))
            .Select(r => new ActoAuditado(r.EntidadTipo, r.EntidadId, r.FechaUtc, true, r.DatosDespues))
            .ToListAsync(ct);
        actos.AddRange(cabeceras.Select(ActividadDeCentros.Extraer));
    }

    internal static IReadOnlyList<AltaCentroDelMes>? Resolver(
        MesAMedir periodo, IEnumerable<CentroMedido> centros, ActividadDeCentros actividad)
    {
        var inicio = periodo.Mes.InicioUtc;
        var fin = periodo.Mes.FinUtc;
        if (inicio < CorteDeMesDeNegocio.InicioAltasConActividadUtc)
            return null;

        var altas = new List<AltaCentroDelMes>();
        foreach (var centro in centros)
        {
            if (!centro.EntraEnLiquidacion || actividad.AltaDelMes(centro, inicio, fin, periodo.CorteUtc) is not { } alta)
                continue;
            var motivo = actividad.Motivo(centro, periodo.CorteUtc, fin, alta);
            altas.Add(new AltaCentroDelMes(centro.ClienteEmpresarialId, centro.Nombre, alta, motivo) { CentroId = centro.Id });
        }

        return altas;
    }
}
