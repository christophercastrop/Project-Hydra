using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using MediatR;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ConfigurarMatrizConcurrenciaCentroCommand(Guid CentroId, Guid? RevisionEsperadaId,
    IReadOnlyList<ParActividades> Pares) : ICommand<Guid>, IComandoInbound;

public interface ILectorMatrizConcurrencia
{
    Task<bool> TodasActivasAsync(Guid[] actividades, CancellationToken ct);
    Task<Guid?> ClienteEmpresarialAsync(Guid centroId, CancellationToken ct);
    Task<MatrizConcurrenciaCentro?> ActualAsync(Guid centroId, CancellationToken ct);
}

public interface IMatricesConcurrenciaCentro : ILectorMatrizConcurrencia
{
    Task BloquearAsync(Guid centroId, CancellationToken ct);
    Task<bool> GuardarAsync(MatrizConcurrenciaCentro revision, CancellationToken ct);
}

public sealed class ConfigurarMatrizConcurrenciaCentroCommandHandler(IAutorizacionInbound autorizacion,
    IMatricesConcurrenciaCentro matrices, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador,
    ITenantActual tenant, ICurrentUserService usuario, ISender mediador, ITransaccionDeComando transaccion, TimeProvider reloj)
    : IRequestHandler<ConfigurarMatrizConcurrenciaCentroCommand, Result<Guid>>
{
    public static readonly Error NoDisponible = Error.Crear("MatrizConcurrencia.NoDisponible",
        "No se puede configurar la coordinación preventiva de este Centro.");
    public static readonly Error Cambio = Error.Crear("MatrizConcurrencia.Cambio",
        "La configuración o el catálogo han cambiado. Revisa las Actividades antes de guardar.");
    public static readonly Error NoValida = Error.Crear("MatrizConcurrencia.NoValida",
        "Revisa las Actividades. La configuración admite hasta 500 pares.");
    public static readonly Error SinCambios = Error.Crear("MatrizConcurrencia.SinCambios",
        "No hay cambios en las incompatibilidades del Centro.");

    public async Task<Result<Guid>> Handle(ConfigurarMatrizConcurrenciaCentroCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);
        if (request.CentroId == Guid.Empty || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty)
            return Result.Fallo<Guid>(NoDisponible);
        if (request.Pares is null || request.Pares.Count > MatrizConcurrenciaCentro.MaximoPares)
            return Result.Fallo<Guid>(NoValida);

        var reglas = request.Pares.ToArray();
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
            var anterior = await matrices.ActualAsync(centro, ct);
            if (anterior?.Id != request.RevisionEsperadaId)
                return Result.Fallo(Cambio);

            MatrizConcurrenciaCentro nueva;
            try
            {
                nueva = MatrizConcurrenciaCentro.Configurar(centro, anterior, reglas, actor, reloj.GetUtcNow().UtcDateTime);
            }
            catch (ArgumentException) { return Result.Fallo(NoValida); }
            catch (InvalidOperationException) { return Result.Fallo(SinCambios); }

            var nuevas = MatrizConcurrenciaCentro.ActividadesDeParesNuevos(anterior, reglas);
            if (!await matrices.TodasActivasAsync(nuevas, ct) || !await matrices.GuardarAsync(nueva, ct))
                return Result.Fallo(Cambio);
            id = nueva.Id;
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
