using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerSucesosCentroQuery(Guid CentroId, DateOnly Dia) : IRequest<SucesosCentroDto?>;

public sealed record MedidaCorrectoraDto(Guid Id, string Medida, DateTime CreadaEnUtc, string? Evidencia, DateTime? ResueltaEnUtc);
public sealed record SucesoPreventivoDto(Guid Id, Guid Version, Guid ZonaId, string Zona, TipoSucesoPreventivo Tipo,
    DateTime OcurridoEnUtc, DateTime RegistradoEnUtc, string Descripcion, IReadOnlyList<Guid> EmpresasPresentesCentro,
    DateTime? ParalizadaEnUtc, IReadOnlyList<Guid>? EmpresasAlParalizar, DateTime? CerradoEnUtc, IReadOnlyList<MedidaCorrectoraDto> Medidas);
public sealed record PropuestaAvisoSucesoDto(Guid SucesoId, MotivoAvisoSuceso Motivo, DateTime PreparadaEnUtc,
    DateTime CortePresenciasEnUtc, IReadOnlyList<Guid> EmpresasDestinatarias);
public sealed record SucesosCentroDto(IReadOnlyList<SucesoPreventivoDto> AbiertosUOcurridosElDia,
    IReadOnlyList<Guid> ZonasConParalizacionAbierta, IReadOnlyList<PropuestaAvisoSucesoDto> PropuestasDeAviso);

public interface ILectorSucesosCentro
{
    Task<List<Guid>> ParalizadasAsync(Guid centro, CancellationToken ct);
    Task<bool> ParalizadaAsync(Guid centro, Guid zona, CancellationToken ct);
    Task<List<PropuestaAvisoSucesoDto>> PropuestasVigentesAsync(Guid[] abiertos, CancellationToken ct);
    Task<List<SucesoPreventivoCentro>> AbiertosODelDiaAsync(Guid centro, DateTime desde, DateTime hasta, CancellationToken ct);
}

public sealed class ObtenerSucesosCentroQueryHandler(ILectorSucesosCentro sucesos, ILectorPlanificacionCentro plan,
    IContratosAccesoQueryContext contratos, IAlcanceDatosService alcance, IAutorizacionInbound autorizacion,
    ISender mediador, IInvalidadorAlcance invalidador, ITenantActual tenant, ICurrentUserService usuario, TimeProvider reloj,
    ILectorMatrizConcurrencia matrices)
    : IRequestHandler<ObtenerSucesosCentroQuery, SucesosCentroDto?>
{
    public async Task<SucesosCentroDto?> Handle(ObtenerSucesosCentroQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct)
            || !SucesoPreventivoCentro.DiaConsultable(request.Dia))
            return null;

        var centro = request.CentroId;
        var dia = DiaDeNegocio.De(reloj.GetUtcNow());
        HashSet<Guid>? cartera = null;
        Guid? clienteEmpresarial = null;
        var resultado = await contratos.EnInstantaneaDeLecturaAsync<SucesosCentroDto?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await Visible(centro, dentro))
                return null;
            cartera = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, dentro))?.ToHashSet();
            clienteEmpresarial = await matrices.ClienteEmpresarialAsync(centro, dentro);
            if (clienteEmpresarial is not { } empresa || cartera is not null && !cartera.Contains(empresa))
                return null;
            var registros = await sucesos.AbiertosODelDiaAsync(centro, DiaDeNegocio.InicioEnUtc(request.Dia),
                DiaDeNegocio.InicioEnUtc(request.Dia.AddDays(1)), dentro);
            if (registros.Any(s => s.TenantId != propietario || s.CentroId != centro))
                return null;
            var ids = registros.Select(s => s.ZonaId).Distinct().ToArray();
            var zonas = (await plan.ZonasAsync(centro, ids, dentro)).ToDictionary(z => z.Id, z => z.Nombre);
            if (ids.Any(id => !zonas.ContainsKey(id)))
                return null;
            var abiertos = registros.Where(s => !s.CerradoEnUtc.HasValue).Select(s => s.Id).ToArray();
            var propuestas = await sucesos.PropuestasVigentesAsync(abiertos, dentro);

            return new SucesosCentroDto(registros.Select(s => new SucesoPreventivoDto(s.Id, s.Version,
                s.ZonaId, zonas[s.ZonaId], s.Tipo, s.OcurridoEnUtc, s.RegistradoEnUtc, s.Descripcion, s.EmpresasPresentesCentro,
                s.ParalizadaEnUtc, s.EmpresasAlParalizar, s.CerradoEnUtc, s.Medidas.OrderBy(m => m.CreadaEnUtc).ThenBy(m => m.Id)
                    .Select(m => new MedidaCorrectoraDto(m.Id, m.Medida, m.CreadaEnUtc, m.Evidencia, m.ResueltaEnUtc)).ToArray()))
                .ToArray(), registros.Where(s => s.ParalizadaEnUtc.HasValue && !s.CerradoEnUtc.HasValue)
                    .Select(s => s.ZonaId).Distinct().Order().ToArray(), propuestas);
        }, ct);

        invalidador.Invalidar();
        if (resultado is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await Visible(centro, ct)
            || await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
            || !ObtenerInicioInboundQueryHandler.MismaCartera(cartera, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.De(reloj.GetUtcNow()) != dia)
            return null;
        return resultado;
    }

    private async Task<bool> Visible(Guid centro, CancellationToken ct) =>
        await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await alcance.CentroVisibleAsync(centro, ct)
        && await contratos.CentrosVigentes.AnyAsync(c => c == centro, ct);
}
