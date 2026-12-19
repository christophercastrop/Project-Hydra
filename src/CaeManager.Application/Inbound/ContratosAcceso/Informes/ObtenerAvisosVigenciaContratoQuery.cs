using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerAvisosVigenciaContratoQuery(Guid ContratoAccesoId, Guid Version)
    : IRequest<PreviaAvisosVigenciaContratoDto?>;

public enum MotivoAvisoVigenciaContrato { Renovacion, CierreAnticipado }
public enum DestinoAvisoVigenciaContrato { EquipoDelCentro, EmpresaParticipante }

/// <summary>Propuesta local. La clave identifica la propuesta, nunca autoriza la entrega.</summary>
public sealed record AvisoVigenciaContratoDto(
    DestinoAvisoVigenciaContrato Destino, Guid? ParticipacionId, string Clave);

public sealed record PreviaAvisosVigenciaContratoDto(
    Guid ContratoAccesoId, Guid Version, MotivoAvisoVigenciaContrato Motivo, DateOnly Fecha,
    IReadOnlyList<AvisoVigenciaContratoDto> Propuestas, int ParticipacionesSinDestino);

public sealed class ObtenerAvisosVigenciaContratoQueryHandler(
    IContratosAccesoQueryContext contratos, IAlcanceDatosService alcance,
    IAutorizacionInbound autorizacion, ISender mediador, IInvalidadorAlcance invalidador, ICurrentUserService usuario)
    : IRequestHandler<ObtenerAvisosVigenciaContratoQuery, PreviaAvisosVigenciaContratoDto?>
{
    public async Task<PreviaAvisosVigenciaContratoDto?> Handle(ObtenerAvisosVigenciaContratoQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || request.Version == Guid.Empty || !await PuedeConsultarAsync())
            return null;

        var actor = await usuario.ObtenerUsuarioActualIdAsync();
        var dia = DiaDeNegocio.Hoy();
        var primera = await LeerAsync();
        if (primera is null)
            return null;

        // El vínculo de una Participación puede cambiar sin editar la ficha del contrato.
        invalidador.Invalidar();
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct) || !await PuedeConsultarAsync())
            return null;
        var ultima = await LeerAsync();
        return ultima is not null && ultima.Motivo == primera.Motivo && ultima.Fecha == primera.Fecha
            && ultima.ParticipacionesSinDestino == primera.ParticipacionesSinDestino
            && ultima.Propuestas.SequenceEqual(primera.Propuestas)
            && await usuario.ObtenerUsuarioActualIdAsync() == actor && DiaDeNegocio.Hoy() == dia ? ultima : null;

        async Task<bool> PuedeConsultarAsync() =>
            await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await mediador.Send(new LineaInboundVigenteQuery(), ct);

        async Task<PreviaAvisosVigenciaContratoDto?> LeerAsync()
        {
            var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratos.ContratosAcceso.AsNoTracking()
                .Where(c => c.Id == request.ContratoAccesoId && c.Version == request.Version), alcance, ct);
            var contrato = await visibles.Include(c => c.Participaciones).SingleOrDefaultAsync(ct);
            if (contrato is null || !await alcance.CentroVisibleAsync(contrato.CentroId, ct)
                || !await contratos.CentrosVigentes.AnyAsync(id => id == contrato.CentroId, ct))
                return null;
            return Preparar(contrato, dia);
        }
    }

    private static PreviaAvisosVigenciaContratoDto? Preparar(ContratoAcceso contrato, DateOnly hoy)
    {
        var cierre = contrato.FechaCierreReal;
        var fin = contrato.FechaFin;
        MotivoAvisoVigenciaContrato motivo;
        DateOnly fecha;
        if (cierre is { } real && contrato.EstadoEfectivo == EstadoContratoAcceso.Finalizado
            && (fin is null || real < fin))
        {
            motivo = MotivoAvisoVigenciaContrato.CierreAnticipado;
            fecha = real;
        }
        else if (cierre is null && contrato.Estado is EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido
            && !contrato.EstaEliminado && contrato.FechaInicio <= hoy
            && fin is { } vence && PrevisionRenovacionInboundDto.EnPlazo(hoy, vence))
        {
            motivo = MotivoAvisoVigenciaContrato.Renovacion;
            fecha = vence;
        }
        else
            return null;

        var propuestas = new List<AvisoVigenciaContratoDto>();
        var sinDestino = 0;
        if (motivo == MotivoAvisoVigenciaContrato.Renovacion)
            Anadir(DestinoAvisoVigenciaContrato.EquipoDelCentro, null, null);
        foreach (var p in contrato.Participaciones.Where(p => p.EstaActiva && p.VigenteEn(hoy) && p.VigenteEn(fecha)).OrderBy(p => p.Id))
        {
            if (p.TenantContratistaId is not { } tec || tec == Guid.Empty || tec == contrato.TenantId
                || contrato.ParticipacionVigenteDe(tec, hoy)?.Id != p.Id || contrato.ParticipacionVigenteDe(tec, fecha)?.Id != p.Id)
            {
                sinDestino++;
                continue;
            }
            Anadir(DestinoAvisoVigenciaContrato.EmpresaParticipante, p.Id, tec);
        }
        return new(contrato.Id, contrato.Version, motivo, fecha, propuestas, sinDestino);

        void Anadir(DestinoAvisoVigenciaContrato destino, Guid? participacion, Guid? tenantTec)
        {
            var datos = FormattableString.Invariant(
                $"vigencia-1|{contrato.TenantId:N}|{contrato.Id:N}|{contrato.Version:N}|{motivo}|{fecha:yyyyMMdd}|{destino}|{participacion:N}|{tenantTec:N}");
            propuestas.Add(new(destino, participacion, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(datos)))));
        }
    }
}
