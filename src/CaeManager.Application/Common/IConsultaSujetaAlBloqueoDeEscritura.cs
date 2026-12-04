namespace CaeManager.Application.Common;

/// <summary>
/// Query que <see cref="GateComercialTenantBehavior{TRequest,TResponse}"/> bloquea como si fuera un comando: existe solo
/// para preparar una escritura que el gate ya rechazaría, y además revela algo que el Tenant actual no tendría por qué ver
/// si no puede escribir. Con el Tenant actual (o el Tenant de origen del Actor real) en un estado que bloquea sus
/// escrituras, el handler no corre y la respuesta es el mismo error que recibiría el comando.
/// <para>
/// Solo cambia el gate comercial: no es un <see cref="ICommandBase"/>, así que el resto de behaviors que distinguen
/// comandos (<see cref="AutorizacionEscrituraBehavior{TRequest,TResponse}"/> entre ellos) la siguen viendo como una Query.
/// Su respuesta tiene que ser <see cref="Domain.Common.Result"/> o <see cref="Domain.Common.Result{T}"/>, como la de un
/// comando: es lo único con lo que el gate sabe construir el fallo.
/// </para>
/// <para>
/// Primer uso: el cotejo de CIF del alta de una Empresa contratista (B-07b, decisión de Chris del 2026-12-03): un Tenant
/// TCE que no puede dar el alta tampoco coteja.
/// </para>
/// </summary>
public interface IConsultaSujetaAlBloqueoDeEscritura;
