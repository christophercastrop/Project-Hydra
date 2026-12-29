using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConfiguracionTenant;

// Interruptor de una cadena de reacción de Inbound (IN-40b; plan de backend Inbound § 3.3). Solo guarda el valor: ninguna
// cadena lo lee todavía, y qué parte de cada cadena obedece a su interruptor lo fija el incremento que la construya.
// Autorización como los ajustes de gobierno del Tenant TCE (pantalla 20): GobernarInbound por la puerta IAutorizacionInbound
// como primera orden (solo el Administrador en su propio Tenant; ni el Gestor CAE, ni el rol Consulta, ni quien opera con una
// Asignación de Operación) y la línea Inbound vigente del Tenant activo (el Administrador de un Tenant TEC en su propio
// Tenant también tiene el papel de origen). Es configuración del Tenant entero: la Asignación de Cartera no aplica.

/// <summary>Pone el interruptor de una cadena; crea la configuración si el Tenant TCE todavía no tenía ninguna.</summary>
/// <param name="VersionEsperada">
/// El <see cref="ConfiguracionInboundTenant.NumeroVersion"/> que se vio en pantalla (<see cref="ConfiguracionInboundDto.NumeroVersion"/>),
/// 0 si se vio la de por omisión. Si no es la guardada, otra persona cambió la configuración a la vez: conflicto, sin
/// guardar nada ni dejar historial.
/// </param>
[AreaDelEncargo("ContratosAcceso")]
public record CambiarInterruptorCadenaInboundCommand(CadenaInbound Cadena, ModoCadena Modo, int VersionEsperada)
    : ICommand, IComandoInbound;

public class CambiarInterruptorCadenaInboundCommandValidator : AbstractValidator<CambiarInterruptorCadenaInboundCommand>
{
    public CambiarInterruptorCadenaInboundCommandValidator()
    {
        RuleFor(c => c.Cadena).IsInEnum();
        RuleFor(c => c.Modo).IsInEnum();
        RuleFor(c => c.VersionEsperada).GreaterThanOrEqualTo(0);
    }
}

public static class ConfiguracionInboundErrores
{
    public static readonly Error SinLineaInbound = Error.Crear(
        "ConfiguracionInbound.SinLineaInbound", "Tu organización no tiene Valida contratado: no hay configuración que cambiar.");

    public static readonly Error Conflicto = Error.Crear(
        "ConfiguracionInbound.Conflicto", "Otra persona ha cambiado la configuración de Valida a la vez. Vuelve a abrirla.");

    public static Error Invalida(string mensaje) => Error.Crear("ConfiguracionInbound.Invalida", mensaje);
}

public class CambiarInterruptorCadenaInboundCommandHandler(
    IConfiguracionInboundTenantRepository repositorio,
    ICurrentUserService currentUser,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    TimeProvider reloj,
    ISender mediador,
    IAutorizacionInbound autorizacionInbound,
    ITenantActual tenant, IAdministradorDelTenantPropietario cuentas)
    : IRequestHandler<CambiarInterruptorCadenaInboundCommand, Result>
{
    public async Task<Result> Handle(CambiarInterruptorCadenaInboundCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GobernarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return Result.Fallo(ConfiguracionInboundErrores.SinLineaInbound);

        if (tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId || usuarioId == Guid.Empty)
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        return await GuardarAjusteInbound.EjecutarAsync(repositorio, unitOfWork, descarteCambios, request.VersionEsperada,
            tenant, propietario, currentUser, usuarioId, autorizacionInbound, mediador, cuentas,
            c => c.CambiarModo(request.Cadena, request.Modo, usuarioId, reloj.GetUtcNow().UtcDateTime), cancellationToken);
    }
}

internal static class GuardarAjusteInbound
{
    internal static async Task<Result> EjecutarAsync(IConfiguracionInboundTenantRepository repositorio,
        IUnitOfWork unitOfWork, IDescarteCambiosPendientes descarteCambios, int versionEsperada,
        ITenantActual tenant, Guid propietario, ICurrentUserService usuario, Guid actor,
        IAutorizacionInbound autorizacion, ISender mediador, IAdministradorDelTenantPropietario cuentas,
        Func<ConfiguracionInboundTenant, bool> cambiar, CancellationToken cancellationToken)
    {
        var existente = await repositorio.ObtenerAsync(cancellationToken);

        // La capacidad y la línea Inbound pueden cambiar durante la lectura. Antes de tocar el
        // agregado rastreado o su historial exigimos también la cuenta propia activa en la base.
        if (tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || await usuario.ObtenerTenantOrigenIdAsync() != propietario
            || !await autorizacion.TieneAsync(CapacidadInbound.GobernarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return Result.Fallo(ConfiguracionInboundErrores.SinLineaInbound);

        if (!await cuentas.EsAdministradorEnBaseAsync(actor, propietario, cancellationToken)
            || tenant.TenantId != propietario)
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        // Se vio otra versión que la guardada (también: se vio la de por omisión y otra persona ya guardó una): conflicto, antes
        // de tocar el agregado, así que no sube la versión ni deja historial.
        if (versionEsperada != (existente?.NumeroVersion ?? 0))
            return Result.Fallo(ConfiguracionInboundErrores.Conflicto);

        var configuracion = existente ?? ConfiguracionInboundTenant.PorOmision();
        bool cambiada;
        try
        {
            cambiada = cambiar(configuracion);
        }
        catch (ArgumentException ex)
        {
            // Solo la invariante del dominio (valor fuera de su lista): la lectura de arriba queda fuera.
            return Result.Fallo(ConfiguracionInboundErrores.Invalida(ex.Message));
        }

        // El mismo modo que ya tenía: nada que guardar, ni versión ni historial (y sin fila, sigue sin haberla).
        if (!cambiada)
            return Result.Exito();

        if (existente is null)
            repositorio.Agregar(configuracion);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException excepcion) when (excepcion is DbUpdateConcurrencyException
                                                   || excepcion.InnerException is DbException { SqlState: "23505" })
        {
            // Dos primeras altas a la vez (índice único en TenantId), dos cambios sobre la misma versión (token de concurrencia)
            // o la misma versión nueva en el historial (su índice único): gana uno, y el otro no deja nada.
            descarteCambios.DescartarCambiosPendientes();
            return Result.Fallo(ConfiguracionInboundErrores.Conflicto);
        }

        return Result.Exito();
    }
}
