using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Empresas;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas.Commands.ReabrirExpedienteVisita;
using CaeManager.Application.Visitas.GestionPorCorreo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Visitas;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Visitas.Queries.ObtenerDetalleVisita;

/// <summary>
/// Alimenta el panel del listado y Visita 360. Devuelve el total de vínculos
/// guardados y los Ids y nombres de los Trabajadores visibles según el mismo
/// criterio que <c>ObtenerVisitaPorIdQuery</c>. El DNI se consulta en la ficha
/// del Trabajador (decisión del 2026-09-24).
/// </summary>
[AreaDelEncargo("Visitas")]
public record ObtenerDetalleVisitaQuery(Guid Id) : IRequest<DetalleVisitaDto?>;

public record TrabajadorVisitaDto(Guid Id, string NombreCompleto);

public record DetalleVisitaDto(
    Guid Id,
    string CentroNombre,
    string ClienteRazonSocial,
    Guid EmpresaId,
    string EmpresaRazonSocial,
    DateOnly FechaInicio,
    DateOnly FechaFin,
    string? Notas,
    bool NotificadoCliente,
    IReadOnlyList<TrabajadorVisitaDto> Trabajadores,
    int TotalTrabajadores,
    TimeOnly? HoraEstimadaAcceso,
    DateTime? FechaHoraSolicitudUtc,
    DateTime? FechaHoraExpedienteCompletoUtc,
    decimal? AntelacionNominalHoras,
    decimal? AntelacionEfectivaHoras,
    TramoAntelacion? Tramo,
    AtribucionUrgencia Atribucion,
    bool CentroRequiereGestionCae = true,
    bool CentroGestionadoPorCorreo = false,
    // FS-11: la ficha de una Visita cancelada ofrece reactivarla, no editarla.
    bool EstaCancelada = false,
    string? MotivoCancelacion = null,
    // «Reactivar» y «Reabrir expediente» envían la versión vista en la ficha.
    Guid Version = default,
    // Visita 360: la página no parte de una fila del listado, así que el detalle trae lo que
    // el Drawer tomaba de ella (origen y urgencia) y los Id que enlazan a Centro 360 y a la
    // página 360 del titular del Centro. EmpresaTitularId es la Empresa
    // titular del Centro (el Cliente empresarial), no un Cliente comercial TALVEG.
    Guid CentroId = default,
    Guid EmpresaTitularId = default,
    OrigenVisita Origen = OrigenVisita.Manual,
    NivelUrgenciaVisita NivelUrgencia = NivelUrgenciaVisita.Normal,
    // Estado guardado (Visita.DocumentacionGestionadaEnUtc): null = por gestionar.
    DateTime? DocumentacionGestionadaEnUtc = null,
    // La «Nota interna» la decide la política única; la página obedece esta bandera para pintar la caja.
    bool NotaInternaVisible = false,
    // Contacto de la Visita (decisión de producto, 2026-10-16): datos personales. Solo llegan con ContactoVisible,
    // que exige la política de lectura de las fichas 360 y el alcance de gestión del Centro, como la ficha de
    // Centro 360. Sin ella llegan a null y la página no pinta la caja.
    bool ContactoVisible = false,
    string? ContactoNombre = null,
    string? ContactoTelefono = null,
    string? ContactoCorreo = null,
    // La conversación en la que se pidió la Visita, o el hilo al que se vinculó después y que hoy tiene sus mensajes. Solo
    // si quien consulta puede abrirla, con la misma regla que las visitas anteriores de Centro 360
    // (ConversacionAbribleDeVisita); si no, la Visita se creó a mano o no se sabe en qué hilo están, es null y los casos
    // no se distinguen.
    Guid? ConversacionOrigenId = null)
{
    // Solo para presentar la acción. El comando revalida la cartera y el sello en su transacción.
    public bool PuedeReabrirExpediente { get; init; }
}

public class ObtenerDetalleVisitaQueryHandler(
    ICentrosQueryContext centrosContext, IEmpresasQueryContext empresasContext,
    ITrabajadoresQueryContext trabajadoresContext, IVisitasQueryContext visitasContext, IAlcanceDatosService alcanceDatos,
    IConfiguracionQueryContext configuracionContext, IPoliticaNotaInterna politicaNotaInterna,
    IComunicacionesQueryContext comunicacionesContext, IIntegracionesQueryContext integracionesContext,
    ICurrentUserService usuarioActual, ITenantActual tenantActual, IDisponibilidadComunicaciones comunicacionesDisponibles)
    : IRequestHandler<ObtenerDetalleVisitaQuery, DetalleVisitaDto?>
{
    public async Task<DetalleVisitaDto?> Handle(ObtenerDetalleVisitaQuery request, CancellationToken cancellationToken)
    {
        var visita = await (
            from v in visitasContext.Visitas
            join centro in centrosContext.Centros on v.CentroId equals centro.Id
            // F3b — ClienteId ahora repunta contra Empresas (join independiente
            // del de EmpresaId de abajo: son dos roles distintos sobre la misma tabla).
            join cliente in empresasContext.Empresas on centro.ClienteId equals cliente.Id
            join empresa in empresasContext.Empresas on centro.EmpresaId equals empresa.Id
            where v.Id == request.Id
            select new
            {
                v.Id,
                CentroId = centro.Id,
                CentroNombre = centro.Nombre,
                centro.GestionCae,
                EmpresaTitularId = cliente.Id,
                ClienteRazonSocial = cliente.RazonSocial,
                EmpresaId = empresa.Id,
                EmpresaRazonSocial = empresa.RazonSocial,
                v.FechaInicio,
                v.FechaFin,
                v.Notas,
                v.NotificadoCliente,
                v.Origen,
                v.HoraEstimadaAcceso,
                v.FechaHoraSolicitudUtc,
                v.FechaHoraExpedienteCompletoUtc,
                v.AntelacionNominalHoras,
                v.AntelacionEfectivaHoras,
                v.Tramo,
                v.Atribucion,
                v.EstaCancelada,
                v.MotivoCancelacion,
                v.Version,
                v.DocumentacionGestionadaEnUtc,
                v.ContactoNombre,
                v.ContactoTelefono,
                v.ContactoCorreo,
                v.ConversacionOrigenId,
                v.CreadoEnUtc
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (visita is null) return null;
        if (!await alcanceDatos.CentroVisibleAsync(visita.CentroId, cancellationToken)) return null;

        // P1-X1: la pantalla ofrece el correo de solicitud de acceso y el zip solo
        // si el Centro requiere gestión CAE y su canal es el correo.
        var requiereGestionCae = visita.GestionCae != ModalidadGestionCae.SinGestionCae;
        var gestionadoPorCorreo = requiereGestionCae
            && await CanalCorreoDeCentro.ResolverAsync(centrosContext, visita.CentroId, cancellationToken) is not null;

        var trabajadorIds = await visitasContext.VisitasTrabajadores
            .Where(vt => vt.VisitaId == request.Id)
            .Select(vt => vt.TrabajadorId)
            .ToListAsync(cancellationToken);

        var trabajadoresVisibles = await alcanceDatos.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        var trabajadorIdsVisibles = trabajadoresVisibles is null
            ? trabajadorIds
            : trabajadorIds.Intersect(trabajadoresVisibles).ToList();
        var trabajadores = await trabajadoresContext.Trabajadores
            .Where(t => trabajadorIdsVisibles.Contains(t.Id))
            .OrderBy(t => t.Apellidos).ThenBy(t => t.Nombre)
            .Select(t => new TrabajadorVisitaDto(t.Id, t.Nombre + " " + t.Apellidos))
            .ToListAsync(cancellationToken);

        // Misma regla que el listado (ObtenerVisitasQuery): una cancelada no es urgente,
        // aunque sus fechas lo fueran.
        var parametros = await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken);
        var nivelUrgencia = visita.EstaCancelada
            ? NivelUrgenciaVisita.Normal
            : CalculadoraUrgenciaVisita.Calcular(
                visita.FechaInicio, visita.FechaFin, DiaDeNegocio.Hoy(), parametros.HorasAvisoVisita, parametros.HorasCriticasVisita);

        var conNotaInterna = await politicaNotaInterna.PuedeLeerAsync(cancellationToken);
        // Mismo criterio que la ficha de Centro 360 (ObtenerCentroPorIdQuery): política de lectura de las fichas 360
        // y alcance de GESTIÓN del Centro. Ver el Centro con la cartera de lectura no basta para ver a la persona.
        var conContacto = conNotaInterna && await alcanceDatos.CentroParaGestionVisibleAsync(visita.CentroId, cancellationToken);

        Guid? conversacionAbrible = null;
        if (visita.ConversacionOrigenId is { } conversacionOrigenId)
        {
            var abribles = await new ConversacionAbribleDeVisita(comunicacionesContext, integracionesContext,
                    alcanceDatos, usuarioActual, tenantActual, comunicacionesDisponibles, politicaNotaInterna)
                .ResolverAsync([new OrigenDeVisita(visita.Id, conversacionOrigenId, visita.CreadoEnUtc)], cancellationToken);
            conversacionAbrible = abribles.TryGetValue(visita.Id, out var hilo) ? hilo : null;
        }

        return new DetalleVisitaDto(
            visita.Id, visita.CentroNombre, visita.ClienteRazonSocial, visita.EmpresaId, visita.EmpresaRazonSocial,
            visita.FechaInicio, visita.FechaFin, conNotaInterna ? visita.Notas : null, visita.NotificadoCliente, trabajadores,
            trabajadorIds.Count, visita.HoraEstimadaAcceso, visita.FechaHoraSolicitudUtc, visita.FechaHoraExpedienteCompletoUtc,
            visita.AntelacionNominalHoras, visita.AntelacionEfectivaHoras, visita.Tramo, visita.Atribucion,
            requiereGestionCae,
            gestionadoPorCorreo,
            visita.EstaCancelada,
            visita.MotivoCancelacion,
            visita.Version,
            visita.CentroId,
            visita.EmpresaTitularId,
            visita.Origen,
            nivelUrgencia,
            visita.DocumentacionGestionadaEnUtc,
            conNotaInterna,
            conContacto,
            conContacto ? visita.ContactoNombre : null,
            conContacto ? visita.ContactoTelefono : null,
            conContacto ? visita.ContactoCorreo : null,
            conversacionAbrible)
        {
            PuedeReabrirExpediente = visita.FechaHoraExpedienteCompletoUtc is not null
                && !visita.EstaCancelada && visita.FechaInicio > DiaDeNegocio.Hoy()
                && visita.Version != Guid.Empty
                && await AutorizacionReaperturaExpediente.ComprobarCentroAsync(
                    usuarioActual, alcanceDatos, visita.CentroId, cancellationToken) is null
        };
    }
}
