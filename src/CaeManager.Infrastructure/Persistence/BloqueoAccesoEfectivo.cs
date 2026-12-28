using System.Runtime.CompilerServices;
using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.EstadoMaterializado;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Persistence;

/// <inheritdoc cref="IBloqueoAccesoEfectivo" />
/// <remarks>
/// Orden de bloqueo, siempre el mismo:
/// <list type="number">
/// <item>el candado compartido de cartera (<see cref="IBloqueoCarteraUsuario"/>) de la cuenta y de su equipo, por Id;</item>
/// <item>las delegaciones entre el Tenant propietario activo y el Tenant de origen de la cuenta, y las de sus asignaciones de
/// acceso heredadas;</item>
/// <item>esas asignaciones heredadas;</item>
/// <item>las Asignaciones de Operación no cerradas del Tenant de origen sobre el Tenant propietario;</item>
/// <item>las Asignaciones de Cartera no cerradas de la cuenta y de su equipo en él, bajo una Asignación de Operación Outbound del
/// Tenant de origen.</item>
/// </list>
/// Retiene las Asignaciones de Operación de los dos servicios porque las dos dan acceso, según el papel activo, y el papel se
/// vuelve a resolver después de retener: elegir una por el papel de antes podría dejar fuera la que cuenta. De las Asignaciones de
/// Cartera solo las de Outbound: en Inbound la cartera no da acceso (<c>AlcanceDatosService</c>). El servicio de una Asignación de
/// Operación y la operación de una Asignación de Cartera se fijan al crearlas y no cambian.
///
/// <para>
/// Las filas van con FOR SHARE y por Id: dos escrituras no se esperan entre sí, y cualquier UPDATE o DELETE de una de ellas sí
/// espera. FOR SHARE pasa por la RLS del Tenant activo como un UPDATE, así que una fila ajena no se bloquea ni se delata. Se
/// retienen también las suspendidas, programadas y desactivadas, para que ninguna cambie de estado a mitad.
/// </para>
///
/// <para>
/// <b>Turno:</b> la retirada en espera pasa antes que las escrituras nuevas. PostgreSQL concede un FOR SHARE sobre una fila ya
/// compartida sin mirar quién espera por ella, así que el turno se comprueba aquí, justo antes de cada FOR SHARE y sobre las
/// mismas filas: si alguien espera para cambiar una, la escritura no se une y responde lo mismo que con la espera agotada. La
/// retirada solo espera a las escrituras que ya habían pasado esa comprobación. Quien espera para cambiar una fila mantiene
/// mientras tanto un bloqueo de tupla en <c>pg_locks</c>, en modo ExclusiveLock o AccessExclusiveLock; el FOR SHARE que espera
/// usa RowShareLock y no cuenta. PostgreSQL no lo toma si esa transacción ya tenía un bloqueo menor de la misma fila: quien
/// retira un acceso bloquea o cambia la fila directamente, sin compartirla antes. Los candados de cartera no lo necesitan:
/// PostgreSQL ya los concede por orden de llegada.
/// </para>
///
/// <para>
/// Cada espera tiene un tope (<see cref="TopeDeEspera"/>), solo para estos bloqueos: al terminar vuelve el que hubiera. Agotado,
/// PostgreSQL responde 55P03 y aquí se traduce a un <see cref="Result"/> fallido; propagado, la estrategia lo trataría como
/// transitorio y repetiría la espera. Un interbloqueo (40P01) sí se propaga, para que la estrategia repita el intento.
/// </para>
///
/// <para>
/// Con Sesión Privilegiada, <see cref="BloquearAsync"/> no bloquea nada: el acceso no sale de estas filas. Sin cuenta o sin
/// Tenant activo tampoco, y la comprobación posterior falla cerrada. <see cref="BloquearCuentaAsync"/> no mira la sesión: la
/// cuenta es la de otra persona.
/// </para>
/// </remarks>
public class BloqueoAccesoEfectivo(
    CaeManagerDbContext dbContext, ITenantActual tenantActual, ICurrentUserService usuarioActual,
    ISesionPrivilegiadaActual sesionPrivilegiada, IBloqueoCarteraUsuario bloqueoCartera) : IBloqueoAccesoEfectivo
{
    internal const string TopeDeEspera = "5s";

    public async Task<Result<EquipoBloqueado>> BloquearAsync(CancellationToken cancellationToken = default)
    {
        ExigirTransaccion();

        var cuenta = await usuarioActual.ObtenerUsuarioActualIdAsync();
        if (await sesionPrivilegiada.ObtenerAsync(cancellationToken) is not null
            || cuenta is not { } usuarioId
            || tenantActual.TenantId is not { } propietario)
            return new EquipoBloqueado(cuenta, new HashSet<Guid>());

        return await RetenerCuentaAsync(
            usuarioId, propietario, await usuarioActual.ObtenerTenantOrigenIdAsync() ?? Guid.Empty, cancellationToken);
    }

    public async Task<Result<EquipoBloqueado>> BloquearCuentaAsync(
        Guid usuarioId, Guid tenantOrigenId, CancellationToken cancellationToken = default)
    {
        ExigirTransaccion();
        return tenantActual.TenantId is { } propietario
            ? await RetenerCuentaAsync(usuarioId, propietario, tenantOrigenId, cancellationToken)
            : new EquipoBloqueado(usuarioId, new HashSet<Guid>());
    }

    private void ExigirTransaccion()
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "El bloqueo del acceso solo dura lo que su transacción: tómalo dentro de ITransaccionDeComando.");
    }

    private async Task<Result<EquipoBloqueado>> RetenerCuentaAsync(
        Guid usuarioId, Guid propietario, Guid origen, CancellationToken cancellationToken)
    {
        try
        {
            var topeAnterior = await CerrojosEstadoMaterializado.FijarTopeDeEsperaAsync(dbContext, TopeDeEspera);
            var cuentas = await BloquearCuentasAsync(usuarioId, cancellationToken);
            var retenidas = await RetenerFilasAsync(usuarioId, [.. cuentas], propietario, origen, cancellationToken);
            await CerrojosEstadoMaterializado.FijarTopeDeEsperaAsync(dbContext, topeAnterior);
            return retenidas
                ? new EquipoBloqueado(usuarioId, cuentas)
                : Result.Fallo<EquipoBloqueado>(BloqueoAccesoEfectivoErrores.EsperaAgotada);
        }
        catch (Exception ex) when (EsEsperaAgotada(ex))
        {
            return Result.Fallo<EquipoBloqueado>(BloqueoAccesoEfectivoErrores.EsperaAgotada);
        }
    }

    private async Task<HashSet<Guid>> BloquearCuentasAsync(Guid usuarioId, CancellationToken cancellationToken)
    {
        // Las mismas cuentas que AlcanceDatosService suma a la cartera del Coordinador CAE. Quien se incorpore después no se
        // añade: pedir una clave menor con las mayores ya tomadas puede acabar en interbloqueo. Lo excluye AmbitoEquipoBloqueado.
        var cuentas = (await dbContext.Users
            .Where(u => u.CoordinadorUsuarioId == usuarioId)
            .Select(u => u.Id)
            .ToListAsync(cancellationToken)).ToHashSet();
        cuentas.Add(usuarioId);
        await bloqueoCartera.BloquearCompartidoAsync(cuentas, cancellationToken);
        return cuentas;
    }

    /// <returns>Falso si alguien esperaba ya para cambiar una de las filas: lo retenido hasta ahí se suelta al deshacer.</returns>
    private async Task<bool> RetenerFilasAsync(
        Guid usuarioId, Guid[] cuentas, Guid propietario, Guid origen, CancellationToken cancellationToken) =>
        await RetenerAsync("DelegacionesTenant",
            $"""
            "TenantClienteId" = {propietario}
              AND ("TenantConsultoraId" = {origen}
                   OR "Id" IN (SELECT "DelegacionTenantId" FROM "AsignacionesOperadorDelegado" WHERE "UsuarioId" = {usuarioId}))
            """, cancellationToken)
        && await RetenerAsync("AsignacionesOperadorDelegado",
            $"""
            "UsuarioId" = {usuarioId}
              AND "DelegacionTenantId" IN (SELECT "Id" FROM "DelegacionesTenant" WHERE "TenantClienteId" = {propietario})
            """, cancellationToken)
        && await RetenerAsync("AsignacionesOperacion",
            $"""
            "PropietarioTenantId" = {propietario} AND "OperadorTenantId" = {origen} AND "Estado" <> 'Cerrada'
              AND "Servicio" IN ('Outbound', 'Inbound')
            """, cancellationToken)
        && await RetenerAsync("AsignacionesCartera",
            $"""
            "PropietarioTenantId" = {propietario} AND "UsuarioId" = ANY({cuentas}) AND "Estado" <> 'Cerrada'
              AND "AsignacionOperacionId" IN (
                  SELECT "Id" FROM "AsignacionesOperacion"
                  WHERE "PropietarioTenantId" = {propietario} AND "OperadorTenantId" = {origen} AND "Servicio" = 'Outbound')
            """, cancellationToken);

    /// <summary>
    /// Retiene las filas de <paramref name="tabla"/> que cumplen <paramref name="filtro"/>, salvo que alguien espere ya para cambiar
    /// una de ellas. Las dos sentencias llevan el mismo filtro, y sus valores van siempre como parámetros.
    /// </summary>
    private async Task<bool> RetenerAsync(string tabla, FormattableString filtro, CancellationToken cancellationToken)
    {
        // Las tuplas en espera se leen una sola vez y casi nunca hay ninguna. pg_locks las da por página y número: juntos, su ctid.
        var hayRetiradaEnEspera = Componer(
            $"""
            SELECT EXISTS (
                SELECT 1 FROM "{tabla}"
                WHERE ctid = ANY (ARRAY(
                    SELECT ('(' || page || ',' || tuple || ')')::tid FROM pg_locks
                    WHERE locktype = 'tuple' AND mode IN ('ExclusiveLock', 'AccessExclusiveLock')
                      AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                      AND relation = '"{tabla}"'::regclass))
                  AND (
            """, filtro, """)) AS "Value" """);
        if ((await dbContext.Database.SqlQuery<bool>(hayRetiradaEnEspera).ToListAsync(cancellationToken)).Single())
            return false;

        var retener = Componer($"""SELECT 1 FROM "{tabla}" WHERE """, filtro, """ ORDER BY "Id" FOR SHARE""");
        await dbContext.Database.ExecuteSqlAsync(retener, cancellationToken);
        return true;
    }

    private static FormattableString Componer(string antes, FormattableString filtro, string despues) =>
        FormattableStringFactory.Create(antes + filtro.Format + despues, filtro.GetArguments());

    /// <summary>EF envuelve el error transitorio cuando el contexto no tiene estrategia de reintentos.</summary>
    internal static bool EsEsperaAgotada(Exception? excepcion) =>
        excepcion is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable }
        || excepcion?.InnerException is { } interior && EsEsperaAgotada(interior);
}