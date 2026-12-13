using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Queries.TieneContratoAccesoVinculado;

/// <summary>
/// El menú lateral, la paleta y los atajos muestran «Mis Clientes» si el Tenant TEC tiene un contrato visible por
/// Participación (también futura) o puede gestionar la lectura de sus documentos. Aunque pierda su última Participación,
/// conserva «Quién lee» con una autorización única vigente, una revocación vigente o un Tenant TCE al que pueda revocar.
///
/// <para>
/// Presentación y nada más: no concede ni quita ninguna lectura; las páginas del grupo se autorizan por su cuenta. Pide la misma
/// capacidad que las peticiones del grupo (<see cref="CapacidadInbound.ParticipanteTec"/>) antes de leer; sin ella responde
/// <c>false</c>. Con un Encargo de administración no pleno el área entera queda fuera y la interfaz lo lee como «no».
/// </para>
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record TieneContratoAccesoVinculadoQuery : IRequest<bool>;

public class TieneContratoAccesoVinculadoQueryHandler(
    ILectorContratosVinculadosTec contratosVinculados, IAutorizacionInbound autorizacionInbound,
    IConsentimientoLecturaQueryContext contexto)
    : IRequestHandler<TieneContratoAccesoVinculadoQuery, bool>
{
    public async Task<bool> Handle(TieneContratoAccesoVinculadoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return false;

        if ((await contratosVinculados.ContratosVinculadosAsync(cancellationToken)).Count > 0)
            return true;

        return await contexto.ConsentimientosLecturaDocumental.Where(c => c.RevocadoEnUtc == null).Select(c => true)
            .Concat(contexto.RevocacionesLecturaTenantTce.Where(r => r.RestablecidaEnUtc == null).Select(r => true))
            .Concat(contexto.TenantsTceConRelacionPropia().Select(t => true))
            .AnyAsync(cancellationToken);
    }
}
