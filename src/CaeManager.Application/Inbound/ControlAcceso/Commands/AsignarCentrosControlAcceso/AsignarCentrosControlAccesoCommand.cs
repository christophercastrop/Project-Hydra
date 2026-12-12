using System.Data.Common;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ControlAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ControlAcceso.Commands.AsignarCentrosControlAcceso;

/// <summary>
/// Fija los Centros en los que una persona con el rol «Control de acceso» opera la portería del Tenant TCE (AF-01).
/// Las bajas se limitan a los Centros de la selección de partida que se desmarcaron. Lo hace quien tiene
/// <see cref="CapacidadInbound.GestionarInbound"/>. La pantalla de asignación solo la abren, hoy, quienes gestionan cuentas
/// (Administrador del Tenant y Dirección CAE) del Tenant TCE; el Operador CAE externo y el Gestor CAE no tienen pantalla desde la que
/// asignar (hueco declarado de AF-01).
///
/// <see cref="CentroIdsDePartida"/> es la selección que quien asigna vio al abrir la pantalla (lo que devolvió
/// <c>ObtenerCentrosDeControlAccesoDeUsuarioQuery</c>). Si difiere de la selección actual, el guardado se rechaza con
/// <see cref="ControlAccesoErrores.CambioConcurrente"/>. Bajo el candado transaccional de la cuenta en el Tenant propietario
/// (<see cref="IUsuarioControlAccesoCentroRepository.BloquearDeUsuarioAsync"/>) se revalidan la capacidad y la cuenta objetivo,
/// se coteja la selección y se escribe.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record AsignarCentrosControlAccesoCommand(Guid UsuarioId, IReadOnlyList<Guid> CentroIds, IReadOnlyList<Guid> CentroIdsDePartida)
    : ICommand, IComandoInbound;

public class AsignarCentrosControlAccesoCommandValidator : AbstractValidator<AsignarCentrosControlAccesoCommand>
{
    public AsignarCentrosControlAccesoCommandValidator()
    {
        RuleFor(c => c.UsuarioId).NotEmpty();
        RuleFor(c => c.CentroIds).NotNull();
        RuleForEach(c => c.CentroIds).NotEmpty();
        RuleFor(c => c.CentroIdsDePartida).NotNull();
        RuleForEach(c => c.CentroIdsDePartida).NotEmpty();
    }
}

public static class ControlAccesoErrores
{
    /// <summary>La cuenta no existe en este Tenant, está desactivada o no tiene el rol: el mismo error para las tres.</summary>
    public static readonly Error UsuarioNoValido = Error.Crear(
        "ControlAcceso.UsuarioNoValido", "Esa persona no tiene el rol de Control de acceso en esta organización.");

    /// <summary>Otra persona cambió a la vez las asignaciones de esta cuenta.</summary>
    public static readonly Error CambioConcurrente = Error.Crear(
        "ControlAcceso.CambioConcurrente", "Otra persona acaba de cambiar los Centros de esta cuenta. Vuelve a abrirla y repite el cambio.");

    /// <summary>El Centro no existe en el Tenant o queda fuera del alcance de quien asigna: el mismo error para las dos.</summary>
    public static readonly Error CentroNoEncontrado = Error.Crear(
        "ControlAcceso.CentroNoEncontrado", "Alguno de los Centros no existe o no está entre los que puedes gestionar.");
}

public class AsignarCentrosControlAccesoCommandHandler(
    IUsuarioControlAccesoCentroRepository repositorio,
    IDirectorioUsuariosService directorioUsuarios,
    ICentrosQueryContext centros,
    IAlcanceDatosService alcanceDatos,
    ITenantActual tenantActual,
    IUnitOfWork unitOfWork,
    IAutorizacionInbound autorizacionInbound,
    ITransaccionDeComando transaccion)
    : IRequestHandler<AsignarCentrosControlAccesoCommand, Result>
{
    public async Task<Result> Handle(AsignarCentrosControlAccesoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (tenantActual.TenantId is not { } tenantId
            || !await EsCuentaValidaAsync(request.UsuarioId, tenantId, cancellationToken))
            return Result.Fallo(ControlAccesoErrores.UsuarioNoValido);

        // Cada intento revalida y vuelve a leer después de tomar el candado.
        return await transaccion.EjecutarAsync(
            ct => AsignarBajoCandadoAsync(request, tenantId, ct), cancellationToken);
    }

    private Task<bool> EsCuentaValidaAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken) =>
        directorioUsuarios.EsCuentaActivaConRolAsync(usuarioId, tenantId, AutoridadSobreCuentas.RolControlAcceso, cancellationToken);

    private async Task<Result> AsignarBajoCandadoAsync(
        AsignarCentrosControlAccesoCommand request, Guid tenantId, CancellationToken cancellationToken)
    {
        await repositorio.BloquearDeUsuarioAsync(tenantId, request.UsuarioId, cancellationToken);

        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await EsCuentaValidaAsync(request.UsuarioId, tenantId, cancellationToken))
            return Result.Fallo(ControlAccesoErrores.UsuarioNoValido);

        var centroIds = request.CentroIds.ToHashSet();
        var alcance = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        var actuales = await repositorio.ObtenerDeUsuarioAsync(request.UsuarioId, cancellationToken);
        var yaAsignados = actuales.Select(a => a.CentroId).ToHashSet();
        var idsEnAlcance = centroIds.Union(yaAsignados)
            .Where(id => alcance is null || alcance.Contains(id))
            .ToList();

        // El contexto aplica los mismos filtros de Tenant y borrado lógico que la lectura de la selección de partida.
        List<Guid> existentesEnAlcance = idsEnAlcance.Count == 0
            ? []
            : await centros.Centros
                .Where(c => idsEnAlcance.Contains(c.Id))
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);
        var seleccionActual = existentesEnAlcance.Where(yaAsignados.Contains).ToHashSet();
        if (!seleccionActual.SetEquals(request.CentroIdsDePartida))
            return Result.Fallo(ControlAccesoErrores.CambioConcurrente);

        if (!centroIds.IsSubsetOf(existentesEnAlcance))
            return Result.Fallo(ControlAccesoErrores.CentroNoEncontrado);

        var aRetirar = actuales
            .Where(a => seleccionActual.Contains(a.CentroId) && !centroIds.Contains(a.CentroId))
            .ToList();
        var aAnadir = centroIds.Where(id => !yaAsignados.Contains(id)).ToList();

        if (aRetirar.Count == 0 && aAnadir.Count == 0)
            return Result.Exito();

        foreach (var asignacion in aRetirar)
            repositorio.Retirar(asignacion);
        foreach (var centroId in aAnadir)
            repositorio.Agregar(new UsuarioControlAccesoCentro(request.UsuarioId, centroId));

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (excepcion.InnerException is DbException { SqlState: "23505" })
        {
            // Red de seguridad tras el candado: si el índice único detiene el guardado, se pide recargar, no se rompe el circuito.
            return Result.Fallo(ControlAccesoErrores.CambioConcurrente);
        }

        return Result.Exito();
    }
}
