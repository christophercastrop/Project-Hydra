using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Riesgos;

public abstract record CambioRiesgoContrato
{
    private CambioRiesgoContrato() { }
    public sealed record Proponer(Guid RiesgoCatalogoId, string? DescripcionOtro = null) : CambioRiesgoContrato;
    public sealed record Reutilizar(Guid ContratoOrigenId, Guid VersionContratoOrigen, Guid RiesgoContratoId, Guid VersionRiesgo)
        : CambioRiesgoContrato;
    public sealed record Decidir(Guid RiesgoContratoId, Guid VersionRiesgo, bool Validar) : CambioRiesgoContrato;
}

[AreaDelEncargo("ContratosAcceso")]
public sealed record GestionarRiesgoContratoCommand(Guid ContratoAccesoId, Guid VersionContrato, CambioRiesgoContrato Cambio)
    : ICommand<Guid>, IComandoInbound;

public interface IRiesgosContrato
{
    void Agregar(RiesgoContrato riesgo);
    Task<RiesgoContrato?> ReleerAsync(Guid contratoId, Guid id, CancellationToken ct);
}

public sealed class GestionarRiesgoContratoCommandHandler(IContratoAccesoRepository contratos,
    IRiesgosContrato riesgos, IContratosAccesoQueryContext consultas, ICatalogoBaseQueryContext catalogo,
    ITenantActual tenant, ICurrentUserService usuario, IActorAuditoria auditoria,
    IAlcanceDatosService alcance, IInvalidadorAlcance invalidador, IAutorizacionInbound autorizacion,
    ITransaccionDeComando transaccion, IUnitOfWork unidad, IBandejaSalidaEventos eventos, TimeProvider reloj)
    : IRequestHandler<GestionarRiesgoContratoCommand, Result<Guid>>
{
    internal static Error Invalido => Error.Crear("RiesgoContrato.Invalido", "Revisa la selección de riesgos y la versión del contrato.");
    private static Error Duplicado => Error.Crear("RiesgoContrato.Duplicado", "Ese riesgo ya figura en el contrato.");

    public async Task<Result<Guid>> Handle(GestionarRiesgoContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, cancellationToken)
            || await GuardaD12.HayImpersonacionAsync(auditoria)
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var id = Guid.Empty;
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            var visto = await ContratoAccesoAutorizacion.ReleerParaTransicionAsync(request.ContratoAccesoId,
                contratos, alcance, invalidador, ct);
            if (visto is null || visto.TenantId != propietario)
                return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
            var contrato = await contratos.ObtenerBloqueandoCierreAsync(visto.Id, ct);
            if (contrato is null || contrato.TenantId != propietario || contrato.CentroId != visto.CentroId
                || contrato.ClienteEmpresarialId != visto.ClienteEmpresarialId
                || !await consultas.CentrosVigentes.AnyAsync(c => c == contrato.CentroId, ct))
                return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
            if (!await PermitidoAsync(contrato, ct))
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
            if (request.VersionContrato == Guid.Empty)
                return Result.Fallo(ContratoAccesoErrores.VersionRequerida);
            if (ConcurrenciaOptimista.Verificar(contrato, request.VersionContrato, "este contrato de acceso") is { } conflicto)
                return Result.Fallo(conflicto);

            var ahora = reloj.GetUtcNow().UtcDateTime;
            var hoy = DiaDeNegocio.De(ahora);
            try
            {
                contrato.ExigirAjustable(hoy < contrato.FechaInicio ? contrato.FechaInicio : hoy, null);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Result.Fallo(ContratoAccesoErrores.TransicionNoPermitida(ex.Message));
            }

            RiesgoContrato riesgo;
            if (request.Cambio is CambioRiesgoContrato.Decidir decision)
            {
                var fila = await riesgos.ReleerAsync(contrato.Id, decision.RiesgoContratoId, ct);
                if (fila is null || fila.TenantId != propietario || decision.VersionRiesgo == Guid.Empty)
                    return Result.Fallo(Invalido);
                if (ConcurrenciaOptimista.Verificar(fila, decision.VersionRiesgo, "este riesgo") is { } obsoleta)
                    return Result.Fallo(obsoleta);
                if (fila.Validado || fila.Descartado)
                    return Result.Fallo(Invalido);
                if (decision.Validar && !await catalogo.CatalogoRiesgos.AnyAsync(r => r.Id == fila.RiesgoId && r.Activo, ct))
                    return Result.Fallo(Invalido);
                riesgo = fila;
            }
            else
            {
                CaeManager.Domain.Inbound.CatalogoBase.RiesgoCatalogo? tipo;
                string? descripcion = null;
                if (request.Cambio is CambioRiesgoContrato.Proponer alta)
                {
                    tipo = await catalogo.CatalogoRiesgos.AsNoTracking().SingleOrDefaultAsync(r => r.Id == alta.RiesgoCatalogoId && r.Activo, ct);
                    descripcion = alta.DescripcionOtro;
                }
                else if (request.Cambio is CambioRiesgoContrato.Reutilizar copia)
                {
                    var seleccion = new SeleccionRiesgosContrato(copia.ContratoOrigenId, copia.VersionContratoOrigen,
                        [new(copia.RiesgoContratoId, copia.VersionRiesgo)]);
                    tipo = (await seleccion.ResolverAsync(contrato, propietario, consultas, catalogo, ct))?.Single();
                }
                else
                    return Result.Fallo(Invalido);
                if (tipo is null)
                    return Result.Fallo(Invalido);
                try
                {
                    riesgo = RiesgoContrato.Proponer(contrato.Id, tipo, actor, descripcion);
                }
                catch (ArgumentException)
                {
                    return Result.Fallo(Invalido);
                }
                if (await consultas.RiesgosContrato.AnyAsync(r => r.ContratoAccesoId == contrato.Id
                    && r.RiesgoId == riesgo.RiesgoId && r.DescripcionOtro == riesgo.DescripcionOtro, ct))
                    return Result.Fallo(Duplicado);
            }

            if (DiaDeNegocio.De(reloj.GetUtcNow()) != hoy || !await PermitidoAsync(contrato, ct))
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
            if (request.Cambio is CambioRiesgoContrato.Decidir resolver)
            {
                if (resolver.Validar)
                {
                    riesgo.Validar(actor, ahora);
                    eventos.Registrar(new RecalcularCumplimientoInbound(contrato.Id, $"riesgo:{riesgo.Id:N}"));
                }
                else
                    riesgo.Descartar(actor, ahora);
            }
            else
                riesgos.Agregar(riesgo);

            try
            {
                await unidad.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (SeleccionRiesgosContrato.CatalogoRetirado(ex))
            {
                return Result.Fallo(Invalido);
            }
            id = riesgo.Id;
            return Result.Exito();
        }, cancellationToken);
        return resultado.EsExitoso ? Result.Exito(id) : Result.Fallo<Guid>(resultado.Error);

        async Task<bool> PermitidoAsync(ContratoAcceso contrato, CancellationToken ct)
        {
            invalidador.Invalidar();
            return tenant.TenantId == propietario && await usuario.ObtenerUsuarioActualIdAsync() == actor
                && !await GuardaD12.HayImpersonacionAsync(auditoria)
                && await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
                && await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
                && (request.Cambio is not CambioRiesgoContrato.Decidir || await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct))
                && await alcance.CentroVisibleAsync(contrato.CentroId, ct)
                && await ContratoAccesoAutorizacion.GestionableAsync(contrato.ClienteEmpresarialId, alcance, ct);
        }
    }
}
