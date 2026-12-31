using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Cumplimiento.Subencargados;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Cumplimiento.Subencargados;

/// <summary>
/// El Administrador del Tenant propietario registra su objeción a un subencargado avisado o activo (#2010, D-7). La
/// objeción no frena el subencargado para los demás Tenants; su efecto lo decide lo que el subencargado admite: si
/// admite exclusión por Tenant, este Tenant deja de usarlo por su conmutador (hoy, la IA); si no, queda constancia de
/// que este Tenant puede resolver sin penalización. Una por Tenant y subencargado, y nunca se edita ni se borra.
/// Quién puede: <see cref="AutorizacionSubencargados.AdministradorDelTenantPropietarioAsync"/>.
/// </summary>
[AreaDelEncargo("Cumplimiento")]
public record ObjetarSubencargadoCommand(Guid SubencargadoId, string Motivo, Guid TenantPropietarioVistoId)
    : ICommand<EfectoObjecionSubencargado>;

public class ObjetarSubencargadoCommandValidator : AbstractValidator<ObjetarSubencargadoCommand>
{
    public ObjetarSubencargadoCommandValidator()
    {
        RuleFor(c => c.SubencargadoId).NotEmpty();
        RuleFor(c => c.TenantPropietarioVistoId).NotEmpty();
        RuleFor(c => c.Motivo).NotEmpty().WithMessage("Indica el motivo de la objeción.")
            .MaximumLength(ObjecionSubencargado.LongitudMaximaMotivo);
    }
}

public class ObjetarSubencargadoCommandHandler(
    ICurrentUserService usuarioActual,
    ITenantActual tenantActual,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IAutorizacionAdminPlataforma autorizacion,
    ITenantsQueryContext tenants,
    IAdministradorDelTenantPropietario administradorEnBase,
    ISubencargadoRepository repositorio,
    ITransaccionDeComando transaccion,
    TimeProvider reloj)
    : IRequestHandler<ObjetarSubencargadoCommand, Result<EfectoObjecionSubencargado>>
{
    public async Task<Result<EfectoObjecionSubencargado>> Handle(ObjetarSubencargadoCommand request, CancellationToken cancellationToken)
    {
        var administrador = await AutorizacionSubencargados.AdministradorDelTenantPropietarioAsync(
            usuarioActual, tenantActual, sesionPrivilegiada, autorizacion, tenants, administradorEnBase, cancellationToken);
        if (administrador.EsFallido)
            return Result.Fallo<EfectoObjecionSubencargado>(administrador.Error);
        if (administrador.Valor.TenantId != request.TenantPropietarioVistoId)
            return Result.Fallo<EfectoObjecionSubencargado>(ErroresSubencargado.SoloAdministradorDelTenantPropietario);

        EfectoObjecionSubencargado efecto = default;
        var resultado = await transaccion.EjecutarConcesionAsync(async ct =>
        {
            if (!await repositorio.BloquearAsync(request.SubencargadoId, ct))
                return Result.Fallo(ConcurrenciaOptimista.Conflicto("este subencargado"));

            var subencargado = await repositorio.ObtenerAsync(request.SubencargadoId, ct);
            if (subencargado is null)
                return Result.Fallo(ErroresSubencargado.NoEncontrado);
            if (!subencargado.AdmiteObjecion)
                return Result.Fallo(ErroresSubencargado.NoAdmiteObjecion);
            if (await repositorio.ExisteObjecionAsync(subencargado.Id, ct))
                return Result.Fallo(ErroresSubencargado.YaObjetado);

            // La fila se sella en el Tenant actual, que es el Tenant propietario del Administrador (no hay contexto cruzado).
            // Se mantiene el índice único como última garantía frente a escrituras simultáneas.
            var objecion = new ObjecionSubencargado(subencargado, administrador.Valor.UsuarioId, request.Motivo, reloj.GetUtcNow().UtcDateTime);
            repositorio.AgregarObjecion(objecion);
            if (!await repositorio.GuardarObjecionAsync(ct))
                return Result.Fallo(ErroresSubencargado.YaObjetado);
            efecto = objecion.Efecto;
            return Result.Exito();
        }, cancellationToken);
        return resultado.EsFallido ? Result.Fallo<EfectoObjecionSubencargado>(resultado.Error) : Result.Exito(efecto);
    }
}
