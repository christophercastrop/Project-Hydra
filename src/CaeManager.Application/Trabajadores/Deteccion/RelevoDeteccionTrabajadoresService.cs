using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Notificaciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Trabajadores.Deteccion;

/// <inheritdoc cref="IRelevoDeteccionTrabajadoresService" />
public class RelevoDeteccionTrabajadoresService(
    ITrabajadoresQueryContext trabajadoresContext, IEmpresasQueryContext empresasContext,
    ITrabajoAnalisisDocumentoRepository colaAnalisis, INotificacionUsuarioRepository notificaciones,
    ICurrentUserService currentUserService) : IRelevoDeteccionTrabajadoresService
{
    public async Task AgregarAsync(
        Documento anterior, Documento nuevo, TipoDocumento tipo, CancellationToken cancellationToken = default)
    {
        if (nuevo.EmpresaId is not { } empresaId)
            return;

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        var seAnaliza = tipo is { LecturaIaActiva: true, DeteccionTrabajadoresActiva: true };
        if (seAnaliza)
            colaAnalisis.Agregar(new TrabajoAnalisisDocumento(nuevo.Id, usuarioId, TipoAnalisisDocumento.DeteccionTrabajadores));

        // Antes del guardado: después, el anterior ya no está en uso y sus detecciones no salen de la consulta.
        var pendientes = await trabajadoresContext.DeteccionesTrabajador
            .CountAsync(d => d.DocumentoId == anterior.Id && !d.Resuelta, cancellationToken);
        if (pendientes == 0)
            return;

        var empresa = await empresasContext.Empresas
            .Where(e => e.Id == empresaId).Select(e => e.RazonSocial).FirstOrDefaultAsync(cancellationToken);
        var gestores = await empresasContext.GestoresDeReferenciaAsync(
            await empresasContext.ClientesVinculadosAsync(empresaId, cancellationToken), cancellationToken);

        // El análisis puede no llegar a proponer nada (no se pudo leer, el Tenant propietario o el Cliente empresarial no lo
        // permiten): el aviso no promete que las propuestas vuelvan, dice qué hacer si no vuelven.
        var mensaje = $"Al renovar {tipo.Nombre} de \"{empresa}\" quedaban sin resolver {pendientes} propuesta(s) de alta o baja del "
            + "documento anterior, que ya no se ofrecen. "
            + (seAnaliza
                ? "Se ha pedido analizar el nuevo, pero puede que no se lea o que no proponga nada: si no aparecen propuestas nuevas, compara tú el listado con los trabajadores de alta."
                : "El nuevo no se analiza: compara tú el listado con los trabajadores de alta.");
        foreach (var destinatario in usuarioId is { } quienRenueva ? gestores.Append(quienRenueva).Distinct() : gestores)
            notificaciones.Agregar(new NotificacionUsuario(
                destinatario, "Propuestas de personal sin resolver", mensaje,
                urlAccion: $"/empresas/{empresaId}/deteccion-trabajadores", textoAccion: "Revisar"));
    }
}
