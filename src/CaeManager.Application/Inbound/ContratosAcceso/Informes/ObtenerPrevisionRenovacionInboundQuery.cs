using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerPrevisionRenovacionInboundQuery(Guid ContratoAccesoId, DateOnly NuevaFechaFin)
    : IRequest<PrevisionRenovacionInboundDto?>;

/// <summary>Solo requisitos obligatorios sin datos de salud.</summary>
public sealed record PendienteRenovacionInboundDto(Guid TipoDocumentoId, string Nombre, int Empresas, int Trabajadores);

/// <summary>El recuento y el desglose excluyen los requisitos sensibles. La previsión no autoriza el acceso.</summary>
public sealed record SituacionRenovacionInboundDto(
    DateOnly Fecha, int ParticipacionesValoradas, int ParticipacionesSinValorar, RecuentoCumplimientoInbound Recuento,
    IReadOnlyList<PendienteRenovacionInboundDto> PendientesDesglosables, bool RequiereRevisionManual);

public sealed record PrevisionRenovacionInboundDto(
    Guid ContratoAccesoId, Guid Version, DateOnly FinActual, SituacionRenovacionInboundDto Actual,
    SituacionRenovacionInboundDto Proyectada)
{
    public int DiasHastaElFin => FinActual.DayNumber - Actual.Fecha.DayNumber;
    public bool SugerirRenovacion => EnPlazo(Actual.Fecha, FinActual);
    internal static bool EnPlazo(DateOnly hoy, DateOnly fin) => fin.DayNumber - hoy.DayNumber is >= 0 and <= 30;
}

public sealed class ObtenerPrevisionRenovacionInboundQueryHandler(
    IContratosAccesoQueryContext contratos, IEvidenciasInboundQueryContext evidencias,
    IPlantillasRequisitosQueryContext plantillas, ITiposDocumentoQueryContext tipos, IAlcanceDatosService alcance,
    IAutorizacionInbound autorizacion, ISender mediador, IInvalidadorAlcance invalidador, ICurrentUserService usuario)
    : IRequestHandler<ObtenerPrevisionRenovacionInboundQuery, PrevisionRenovacionInboundDto?>
{
    public async Task<PrevisionRenovacionInboundDto?> Handle(ObtenerPrevisionRenovacionInboundQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;

        var hoy = DiaDeNegocio.Hoy();
        var actor = await usuario.ObtenerUsuarioActualIdAsync();
        var informe = await contratos.EnInstantaneaDeLecturaAsync<PrevisionRenovacionInboundDto?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await alcance.OperaDesdeElLadoDeGestionAsync(dentro))
                return null;
            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(
                contratos.ContratosAcceso.AsNoTracking().Where(c => c.Id == request.ContratoAccesoId), alcance, dentro);
            var centro = await visibles.Select(c => (Guid?)c.CentroId).SingleOrDefaultAsync(dentro);
            if (centro is not { } centroId
                || !await alcance.CentroVisibleAsync(centroId, dentro)
                || !await contratos.CentrosVigentes.AnyAsync(id => id == centroId, dentro))
                return null;

            var centros = await ValoracionCumplimientoInbound.CargarCentrosAsync(
                contratos, evidencias, plantillas, tipos, alcance, [centroId], hoy, dentro,
                soloContrato: request.ContratoAccesoId, incluirAsignadosSinEvidencia: true);
            // Una ampliación del general no prorroga una Participación con fechas propias.
            if (centros is not [var datos] || datos.Contratos is not [var contrato] || contrato.InicioGeneralSiAcotado is not null
                || contrato.FechaFin is not { } fin || request.NuevaFechaFin <= fin || contrato.FechaCierreReal is not null)
                return null;

            // Se cambia solo el día del cálculo. No se toca el contrato ni se anticipan futuras altas de documentos.
            var futuras = await ValoradorRequisitoInbound.ExigidosAsync(contratos, plantillas, tipos,
                centroId, [contrato], request.NuevaFechaFin, false, dentro,
                sujetos: datos.AsignadosDelInforme?.SelectMany(g => g.Select(id => (contrato.Id, id))));
            return new PrevisionRenovacionInboundDto(contrato.Id, contrato.Version, fin, Situacion(datos, hoy),
                Situacion(datos with { Exigencias = futuras }, request.NuevaFechaFin));
        }, ct);
        if (informe is null)
            return null;

        // Fuera de la instantánea, comprobar que la previsión sigue correspondiendo al mismo contrato visible.
        invalidador.Invalidar();
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || !await alcance.OperaDesdeElLadoDeGestionAsync(ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;
        var actuales = await ContratoAccesoAutorizacion.VisiblesAsync(contratos.ContratosAcceso.AsNoTracking()
            .Where(c => c.Id == request.ContratoAccesoId && c.Version == informe.Version), alcance, ct);
        var actual = await actuales.Select(c => (Guid?)c.CentroId).SingleOrDefaultAsync(ct);
        return actual is { } id && await alcance.CentroVisibleAsync(id, ct)
            && await contratos.CentrosVigentes.AnyAsync(c => c == id, ct)
            && await usuario.ObtenerUsuarioActualIdAsync() == actor && DiaDeNegocio.Hoy() == hoy ? informe : null;
    }

    private static SituacionRenovacionInboundDto Situacion(ValoracionCumplimientoInbound.DatosCentro datos, DateOnly dia)
    {
        var participaciones = ValoracionCumplimientoInbound.ValorarPorParticipacion(datos, dia);
        var todos = participaciones.SelectMany(p => p.Requisitos).ToList();
        var requisitos = todos.Where(r => !r.ReservadoEnPrevision && !r.Valorado.RevelaSalud
            && datos.Exigencias.Tipo(r.TipoDocumentoId)?.RevelaSalud == false).ToList();
        var pendientes = requisitos.Where(r => !ValoracionCumplimientoInbound.AlDia(r.Valorado))
            .GroupBy(r => r.TipoDocumentoId)
            .Select(g => new PendienteRenovacionInboundDto(g.Key, g.First().Valorado.Nombre,
                g.Count(r => r.TrabajadorOrigenId is null), g.Count(r => r.TrabajadorOrigenId is not null)))
            .OrderBy(p => p.Nombre, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.TipoDocumentoId).ToArray();
        var vigentes = datos.Contratos.Single().Participaciones.Count(p => p.VigenteEn(dia));
        return new(dia, participaciones.Count, vigentes - participaciones.Count, RecuentoCumplimientoInbound.De(requisitos),
            pendientes, vigentes != participaciones.Count || todos.Count != requisitos.Count);
    }
}
