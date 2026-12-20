using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using Microsoft.EntityFrameworkCore;
using MediatR;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record GestionarSucesoCentroCommand(Guid CentroId, OperacionSuceso Operacion) : ICommand<Guid>, IComandoInbound;

public abstract record OperacionSuceso;
public sealed record RegistrarSuceso(Guid ZonaId, TipoSucesoPreventivo Tipo, DateTime OcurridoEnUtc, string Descripcion)
    : OperacionSuceso;
public abstract record ModificarSuceso(Guid SucesoId, Guid Version) : OperacionSuceso;
public sealed record ParalizarZona(Guid SucesoId, Guid Version) : ModificarSuceso(SucesoId, Version);
public sealed record AnadirMedidaCorrectora(Guid SucesoId, Guid Version, string Medida) : ModificarSuceso(SucesoId, Version);
public sealed record ResolverMedidaCorrectora(Guid SucesoId, Guid Version, Guid MedidaId, string Evidencia)
    : ModificarSuceso(SucesoId, Version);
public sealed record CerrarSuceso(Guid SucesoId, Guid Version) : ModificarSuceso(SucesoId, Version);

public interface ISucesosPreventivosCentro
{
    Task<SucesoPreventivoCentro?> ParaEditarAsync(Guid centro, Guid id, CancellationToken ct);
    void Agregar(SucesoPreventivoCentro suceso);
    void Agregar(MedidaCorrectoraCentro medida);
    Task ProponerAvisoAsync(SucesoPreventivoCentro suceso, MotivoAvisoSuceso motivo, CancellationToken ct);
    Task<bool> GuardarAsync(CancellationToken ct);
}

public sealed class GestionarSucesoCentroCommandHandler(IAutorizacionInbound autorizacion,
    IMatricesConcurrenciaCentro matrices, IPlanificacionCentro plan, ISucesosPreventivosCentro sucesos,
    IBitacoraAccesoQueryContext bitacora, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador,
    ITenantActual tenant, ICurrentUserService usuario, ISender mediador, ITransaccionDeComando transaccion, TimeProvider reloj)
    : IRequestHandler<GestionarSucesoCentroCommand, Result<Guid>>
{
    public static readonly Error NoDisponible = Error.Crear("SucesoCentro.NoDisponible",
        "No se puede configurar la coordinación preventiva de este Centro.");
    public static readonly Error Cambio = Error.Crear("SucesoCentro.Cambio",
        "Revisa la versión del suceso, la zona y las medidas pendientes.");
    public static readonly Error NoValida = Error.Crear("SucesoCentro.NoValida",
        "Revisa la fecha y el detalle del suceso. Evita incluir datos personales.");

    public async Task<Result<Guid>> Handle(GestionarSucesoCentroCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);
        if (request.CentroId == Guid.Empty || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return Result.Fallo<Guid>(NoDisponible);
        var centro = request.CentroId;
        Guid id = default;
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            invalidador.Invalidar();
            if (await matrices.ClienteEmpresarialAsync(centro, ct) is not { } clienteEmpresarial
                || !await PermitidoAsync(clienteEmpresarial, ct))
                return Result.Fallo(NoDisponible);
            await matrices.BloquearAsync(centro, ct);
            invalidador.Invalidar();
            if (await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
                || !await PermitidoAsync(clienteEmpresarial, ct))
                return Result.Fallo(NoDisponible);
            SucesoPreventivoCentro suceso;
            if (request.Operacion is RegistrarSuceso alta)
            {
                if (alta.OcurridoEnUtc.Kind != DateTimeKind.Utc || !SucesoPreventivoCentro.DiaConsultable(DiaDeNegocio.De(alta.OcurridoEnUtc))
                    || alta.OcurridoEnUtc > reloj.GetUtcNow().UtcDateTime || alta.OcurridoEnUtc.Ticks % 10 != 0)
                    return Result.Fallo(NoValida);
                if (await plan.ZonaAsync(centro, alta.ZonaId, ct) is not { RetiradaEnUtc: null } zona)
                    return Result.Fallo(Cambio);
                var presentes = await PresentesAhora.EntradasAbiertas(bitacora, centro, alta.OcurridoEnUtc)
                    .Select(r => r.EmpresaContratistaId).Distinct().ToListAsync(ct);
                try
                {
                    suceso = new(zona, alta.Tipo, alta.OcurridoEnUtc, alta.Descripcion, presentes, actor, reloj.GetUtcNow().UtcDateTime);
                }
                catch (ArgumentException) { return Result.Fallo(NoValida); }
                sucesos.Agregar(suceso);
            }
            else if (request.Operacion is ModificarSuceso cambio)
            {
                if (await sucesos.ParaEditarAsync(centro, cambio.SucesoId, ct) is not { } actual || actual.Version != cambio.Version)
                    return Result.Fallo(Cambio);
                suceso = actual;
                var ahora = reloj.GetUtcNow().UtcDateTime;
                try
                {
                    switch (cambio)
                    {
                        case ParalizarZona:
                            var alParalizar = await PresentesAhora.EntradasAbiertas(bitacora, centro, ahora)
                                .Select(r => r.EmpresaContratistaId).Distinct().ToListAsync(ct);
                            suceso.Paralizar(actor, ahora, alParalizar);
                            break;
                        case AnadirMedidaCorrectora nueva:
                            var medidaId = suceso.AnadirMedida(nueva.Medida, actor, ahora);
                            sucesos.Agregar(suceso.Medidas.Single(m => m.Id == medidaId));
                            break;
                        case ResolverMedidaCorrectora resolver:
                            suceso.ResolverMedida(resolver.MedidaId, resolver.Evidencia, actor, ahora);
                            break;
                        case CerrarSuceso:
                            suceso.Cerrar(actor, ahora);
                            break;
                        default:
                            return Result.Fallo(NoValida);
                    }
                }
                catch (ArgumentException) { return Result.Fallo(NoValida); }
                catch (InvalidOperationException) { return Result.Fallo(Cambio); }
            }
            else
                return Result.Fallo(NoValida);
            id = suceso.Id;
            if (request.Operacion is RegistrarSuceso { Tipo: TipoSucesoPreventivo.Accidente })
                await sucesos.ProponerAvisoAsync(suceso, MotivoAvisoSuceso.Accidente, ct);
            if (request.Operacion is RegistrarSuceso { Tipo: TipoSucesoPreventivo.Paralizacion } or ParalizarZona)
                await sucesos.ProponerAvisoAsync(suceso, MotivoAvisoSuceso.Paralizacion, ct);
            if (id == Guid.Empty || !await sucesos.GuardarAsync(ct))
                return Result.Fallo(Cambio);
            invalidador.Invalidar();
            if (await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
                || !await PermitidoAsync(clienteEmpresarial, ct))
                return Result.Fallo(NoDisponible);
            return Result.Exito();
        }, cancellationToken);
        return resultado.EsExitoso ? Result.Exito(id) : Result.Fallo<Guid>(resultado.Error);

        async Task<bool> PermitidoAsync(Guid clienteEmpresarial, CancellationToken ct) =>
            tenant.TenantId == propietario && await usuario.ObtenerUsuarioActualIdAsync() == actor
            && await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            && await ContratoAccesoAutorizacion.GestionableAsync(clienteEmpresarial, alcance, ct)
            && await alcance.CentroVisibleAsync(centro, ct)
            && await mediador.Send(new LineaInboundVigenteQuery(), ct);
    }
}
