using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>Solo con la autoridad para consultar los contratos vinculados de la cuenta propia.</summary>
internal sealed class NombresDestinatariosTec(
    IAutorizacionInbound autorizacion, ISesionPrivilegiadaActual sesion, IActorAuditoria actor,
    ICurrentUserService usuario, ITenantActual tenant, IAdministradorDelTenantPropietario administrador,
    ILectorContratosVinculadosTec contratos) : NombresDestinatariosDocumento
{
    internal override async Task<RotulosDestinatarios> LeerAutorizadosAsync(CancellationToken cancellationToken)
    {
        var autoridad = await AutoridadDecisionTenantTec.ComprobarAsync(
            autorizacion, sesion, actor, usuario, tenant, administrador, cancellationToken);
        if (!autoridad.EsExitoso)
            return RotulosDestinatarios.SinNombres;

        var vinculados = await contratos.ContratosVinculadosAsync(cancellationToken);
        return new(vinculados.Select(c =>
            new NombreDestinatario(c.TenantTceId, c.NombreTce, c.CentroId, c.CentroNombre)).ToList());
    }
}
