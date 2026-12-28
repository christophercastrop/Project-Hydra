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
/// se cotejan la selección y las bajas visibles y se escribe. Un Centro de baja solo se puede conservar o retirar.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record AsignarCentrosControlAccesoCommand(Guid UsuarioId, IReadOnlyList<Guid> CentroIds, IReadOnlyList<Guid> CentroIdsDePartida)
    : ICommand, IComandoInbound
{
    /// <summary>Permite detectar que el Centro causó baja después de abrir la pantalla, antes de retirar sin aviso.</summary>
    public IReadOnlyList<Guid> CentroIdsDeBajaDePartida { get; init; } = [];
}

public class AsignarCentrosControlAccesoCommandValidator : AbstractValidator<AsignarCentrosControlAccesoCommand>
{
    public AsignarCentrosControlAccesoCommandValidator()
    {
        RuleFor(c => c.UsuarioId).NotEmpty();
        RuleFor(c => c.CentroIds).NotNull();
        RuleForEach(c => c.CentroIds).NotEmpty();
        RuleFor(c => c.CentroIdsDePartida).NotNull();
        RuleForEach(c => c.CentroIdsDePartida).NotEmpty();
        RuleFor(c => c.CentroIdsDeBajaDePartida).NotNull();
        RuleForEach(c => c.CentroIdsDeBajaDePartida).NotEmpty();
    }
}

public static class ControlAccesoErrores
{
    /// <summary>La cuenta no existe en este Tenant, está desactivada o no tiene el rol: el mismo error para las tres.</summary>
    public static readonly Error UsuarioNoValido = Error.Crear(
        "ControlAcceso.UsuarioNoValido", "Esa persona no tiene el rol de Control de acceso en esta organización.");

    /// <summary>Cambió la selección de partida o la vigencia de un Centro asignado.</summary>
    public static readonly Error CambioConcurrente = Error.Crear(
        "ControlAcceso.CambioConcurrente", "Ha cambiado la asignación o el estado de algún Centro. Vuelve a abrir la pantalla y repite el cambio.");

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

        // Cada intento revalida y vuelve a leer después de tomar el candado. Si se pierde la respuesta del COMMIT, no se repite.
        try
        {
            return await transaccion.EjecutarConRecuperacionAsync(
                ct => AsignarBajoCandadoAsync(request, tenantId, ct), cancellationToken);
        }
        // Un intento sin altas ni bajas no deja fila que acredite su confirmación, y tampoco había nada que confirmar.
        catch (ConfirmacionDeComandoInciertaException) when (_sinCambios)
        {
            return Result.Exito();
        }
    }

    private bool _sinCambios;

    private Task<bool> EsCuentaValidaAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken) =>
        directorioUsuarios.EsCuentaActivaConRolAsync(usuarioId, tenantId, AutoridadSobreCuentas.RolControlAcceso, cancellationToken);

    private async Task<Result> AsignarBajoCandadoAsync(
        AsignarCentrosControlAccesoCommand request, Guid tenantId, CancellationToken cancellationToken)
    {
        _sinCambios = false;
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

        // Sin recorte de cartera, los Ids enviados aún pueden ser ajenos al Tenant propietario.
        if (alcance is null)
            idsEnAlcance = await VigentesAsync(idsEnAlcance, cancellationToken);
        var bajasGestionables = await CentrosDeBajaDePorteria.GestionablesAsync(
            repositorio, alcanceDatos, yaAsignados.Except(idsEnAlcance).ToArray(), cancellationToken);
        var aBloquear = idsEnAlcance.Union(bajasGestionables.Keys).ToHashSet();
        if (aBloquear.Count > 0)
            await repositorio.BloquearVigenciaDeCentrosAsync(aBloquear);

        // La primera lectura solo elige los cerrojos. El cotejo exige releer tras la espera.
        var vigentes = await VigentesAsync(idsEnAlcance, cancellationToken);
        var bajas = await CentrosDeBajaDePorteria.GestionablesAsync(
            repositorio, alcanceDatos, yaAsignados.Except(vigentes).ToArray(), cancellationToken);
        var seleccionActual = vigentes.Where(yaAsignados.Contains).Union(bajas.Keys).ToHashSet();
        if (!aBloquear.IsSupersetOf(bajas.Keys)
            || !seleccionActual.SetEquals(request.CentroIdsDePartida)
            || !bajas.Keys.ToHashSet().SetEquals(request.CentroIdsDeBajaDePartida))
            return Result.Fallo(ControlAccesoErrores.CambioConcurrente);

        if (!centroIds.IsSubsetOf(vigentes.Concat(bajas.Keys)))
            return Result.Fallo(ControlAccesoErrores.CentroNoEncontrado);

        var aRetirar = actuales
            .Where(a => seleccionActual.Contains(a.CentroId) && !centroIds.Contains(a.CentroId))
            .ToList();
        var aAnadir = centroIds.Where(id => !yaAsignados.Contains(id)).ToList();

        if (aRetirar.Count == 0 && aAnadir.Count == 0)
        {
            _sinCambios = true;
            return Result.Exito();
        }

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

    private async Task<List<Guid>> VigentesAsync(List<Guid> ids, CancellationToken cancellationToken) =>
        ids.Count == 0
            ? []
            : await centros.Centros
                .Where(c => ids.Contains(c.Id) && !c.EstaEliminado)
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);
}
