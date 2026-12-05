using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using MediatR;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Queries.TieneContratoAccesoVinculado;

/// <summary>
/// ¿Tiene el Tenant activo, como Tenant TEC, al menos un contrato de acceso de un Tenant TCE vinculado consigo, en cualquier
/// estado? Es la señal con la que la interfaz decide si el menú lateral, la paleta y los atajos enseñan el grupo «Mis Clientes»
/// (bloqueo de usabilidad n.º 4, opción A, Chris 2026-12-05; sustituye a la condición de D6 del 2026-11-17, que pedía una
/// autorización de lectura documental concedida).
///
/// <para>
/// Lee solo <see cref="ILectorContratosVinculadosTec"/> (la función DEFINER <c>app_inbound_tec_contratos_vinculados()</c>): toma el
/// Tenant TEC del contexto firmado, no cuenta un contrato del propio Tenant ni uno eliminado, y solo lista los de Tenants TCE con la
/// línea Inbound vigente. Un contrato de un Tenant TCE sin esa línea no abre el grupo. Ningún estado del contrato se excluye
/// (Pendiente de confirmar, Activo, Suspendido, Finalizado, Cancelado o Rechazado).
/// </para>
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
    ILectorContratosVinculadosTec contratosVinculados, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<TieneContratoAccesoVinculadoQuery, bool>
{
    public async Task<bool> Handle(TieneContratoAccesoVinculadoQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return false;

        return (await contratosVinculados.ContratosVinculadosAsync(cancellationToken)).Count > 0;
    }
}
