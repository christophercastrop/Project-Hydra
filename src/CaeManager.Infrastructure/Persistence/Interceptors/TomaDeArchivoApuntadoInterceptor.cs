using System.Data.Common;
using System.Runtime.CompilerServices;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Archivos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Infrastructure.Persistence.Interceptors;

/// <summary>
/// La fila que estrena una clave del almacén de archivos quita, en su misma transacción, el apunte de esa clave
/// (<see cref="Domain.Archivos.ArchivoPendienteDeReferencia"/>). Así un barrido de archivos sin dueño y el guardado que está
/// usando uno se excluyen: los dos necesitan la misma fila de la tabla de apuntes, y el que llega después espera y ve lo que
/// hizo el otro (issue #2123). Con la purga se comparte además un candado por Tenant propietario y archivo. Se toma
/// incluso si todavía no hay apunte, para cubrir el guardado iniciado antes de que la purga confirmase su apunte.
///
/// <para>
/// Va en todo <see cref="CaeManagerDbContext"/> y no en cada comando: lo cumple cualquier guardado por el
/// <c>ChangeTracker</c>, también los que se escriban mañana. Las columnas son las mismas que mira
/// <see cref="RecuentoArchivosSinDueno"/>. Lo que no pasa por el <c>ChangeTracker</c> lo congela
/// <c>ClavesDeArchivoSoloPorElChangeTrackerTests</c>.
/// </para>
/// <para>
/// <b>Cómo.</b> En <c>SavingChanges</c> recoge las claves y, si hay alguna, exige transacción para el lote. Justo antes del
/// primer comando del lote, dentro de esa transacción (o del punto de guardado en la del llamador), borra los apuntes. Si el
/// guardado falla o se deshace, el apunte vuelve con el <c>ROLLBACK</c>. Se usa <c>DELETE</c> y no <c>SELECT … FOR UPDATE</c>
/// porque <c>cae_app_runtime</c> no tiene <c>UPDATE</c> sobre esa tabla, que es lo que PostgreSQL exige para bloquear una fila
/// leyéndola.
/// </para>
/// <para>
/// <b>Con apunte, el archivo tiene que estar.</b> Quien borra un archivo sin dueño deja su apunte: si el apunte sigue y el
/// archivo no, la clave está muerta y no se guarda (<see cref="ArchivoSubidoNoDisponibleException"/>). Si el almacén no
/// responde tampoco se guarda, pero sin decir que el archivo no está. Sin apunte no se mira el disco: o la clave ya la usa otra
/// fila, o es anterior a los apuntes, y en los dos casos ningún barrido la toca.
/// </para>
/// <para>
/// <b>Orden de los candados.</b> Las claves de un guardado se toman siempre en orden ordinal, igual que en el barrido, así que
/// dos guardados no se cruzan por ellas. Los candados que toma un comando antes de guardar (el del Documento, el de la Empresa)
/// van siempre delante, porque los apuntes se toman ya dentro del <c>SaveChanges</c>; el barrido no toma ninguno de aquellos.
/// </para>
/// <para>
/// <b>El logotipo con Aprovisionamiento.</b> Soporte TALVEG lo guarda con <c>cae_app_aprovisionamiento</c>, que no tiene permiso
/// alguno sobre los apuntes: ni los crea ni los quita. Su comando genera la clave y la guarda sin apuntarla, así que no hay nada
/// que tomar, y sin apunte ningún barrido toca el archivo. Solo se salta esa columna con ese rol: cualquier otra que estrenase
/// una clave así la rechaza la base.
/// </para>
/// </summary>
public sealed class TomaDeArchivoApuntadoInterceptor(IServiceProvider servicios)
    : SaveChangesInterceptor, IDbCommandInterceptor, IDbTransactionInterceptor
{
    private readonly ConditionalWeakTable<DbContext, Guardado> _porContexto = new();
    private IReadOnlyList<CampoReferenciaArchivo>? _campos;

    /// <summary>Una clave que una fila estrena, con el Tenant propietario de la fila.</summary>
    private readonly record struct Estrenada(Guid TenantId, string Clave, bool EsLogo);

    private sealed class Guardado
    {
        /// <summary>Sin repetir y en el orden en que se toman.</summary>
        public IReadOnlyList<Estrenada> Claves { get; set; } = [];

        /// <summary>Vuelve a <c>false</c> con cada transacción o punto de guardado: un reintento de EF empieza de cero.</summary>
        public bool Tomadas { get; set; }

        public AutoTransactionBehavior? TransaccionPrevia { get; set; }
    }

    /// <summary>
    /// Las columnas que guardan una clave. Aquí no se exige que estén las de todos los módulos declarados: lo exige quien cuenta
    /// o borra, que sin ellas no se ejecuta, y las toma del mismo contenedor. Un guardado no puede caer por esa declaración.
    /// </summary>
    internal IReadOnlyList<CampoReferenciaArchivo> Campos => _campos ??= RecuentoArchivosSinDueno.CamposDelNucleo
        .Concat(CampoReferenciaArchivo.ParaGuardado(servicios)).ToList();

    // ── Antes de guardar: qué claves estrena ─────────────────────────────────

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Preparar(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Preparar(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void Preparar(DbContext? contexto)
    {
        if (contexto is null)
            return;

        var claves = contexto.ChangeTracker.Entries().SelectMany(ClavesQueEstrena).Distinct()
            .OrderBy(c => c.Clave, StringComparer.Ordinal).ThenBy(c => c.TenantId).ToList();
        if (claves.Count == 0 && !_porContexto.TryGetValue(contexto, out _))
            return;

        // Sin punto de guardado, un fallo dejaría el apunte quitado en la transacción del llamador, que podría confirmarla.
        if (claves.Count > 0 && contexto.Database is { CurrentTransaction: not null, AutoSavepointsEnabled: false })
            throw new InvalidOperationException(
                "Un guardado que estrena una clave de archivo dentro de una transacción necesita los puntos de guardado automáticos de EF.");

        var guardado = _porContexto.GetOrCreateValue(contexto);
        guardado.Claves = claves;
        guardado.Tomadas = false;
        // Un guardado de un solo comando va sin transacción, y con la del llamador sin punto de guardado: el apunte se perdería
        // aunque el guardado fallara. Si el sellado de Tenant ya la ha forzado, la repone él, que termina antes que este; y si
        // quedó forzada por un guardado que no llegó a ejecutarse, el valor bueno es el que ya está anotado.
        if (claves.Count > 0 && contexto.Database.AutoTransactionBehavior != AutoTransactionBehavior.Always)
        {
            guardado.TransaccionPrevia ??= contexto.Database.AutoTransactionBehavior;
            contexto.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
        }
    }

    private IEnumerable<Estrenada> ClavesQueEstrena(EntityEntry entrada)
    {
        if (entrada.State is not (EntityState.Added or EntityState.Modified))
            yield break;

        foreach (var campo in Campos)
        {
            if (!campo.Entidad.IsInstanceOfType(entrada.Entity))
                continue;
            var propiedad = entrada.Property(campo.Campo);
            if ((entrada.State == EntityState.Added || propiedad.IsModified) && propiedad.CurrentValue is string { Length: > 0 } clave)
                yield return new(entrada.Entity switch
                {
                    Tenant tenant => tenant.Id,
                    EntidadConTenant deTenant => deTenant.TenantId,
                    _ => throw new InvalidOperationException($"{campo.Entidad.Name} guarda una clave de archivo y no tiene Tenant propietario.")
                }, ArchivoPendienteDeReferencia.FormaDelApunte(clave), entrada.Entity is Tenant);
        }
    }

    // ── Dentro de la transacción del lote ────────────────────────────────────

    DbTransaction IDbTransactionInterceptor.TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        EmpezarDeNuevo(eventData.Context);
        return result;
    }

    ValueTask<DbTransaction> IDbTransactionInterceptor.TransactionStartedAsync(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken)
    {
        EmpezarDeNuevo(eventData.Context);
        return new(result);
    }

    void IDbTransactionInterceptor.CreatedSavepoint(DbTransaction transaction, TransactionEventData eventData) =>
        EmpezarDeNuevo(eventData.Context);

    Task IDbTransactionInterceptor.CreatedSavepointAsync(
        DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken)
    {
        EmpezarDeNuevo(eventData.Context);
        return Task.CompletedTask;
    }

    private void EmpezarDeNuevo(DbContext? contexto)
    {
        if (contexto is not null && _porContexto.TryGetValue(contexto, out var guardado))
            guardado.Tomadas = false;
    }

    InterceptionResult<DbDataReader> IDbCommandInterceptor.ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        TomarAsync(command, eventData, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    async ValueTask<InterceptionResult<DbDataReader>> IDbCommandInterceptor.ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken)
    {
        await TomarAsync(command, eventData, cancellationToken);
        return result;
    }

    InterceptionResult<int> IDbCommandInterceptor.NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        TomarAsync(command, eventData, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    async ValueTask<InterceptionResult<int>> IDbCommandInterceptor.NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken)
    {
        await TomarAsync(command, eventData, cancellationToken);
        return result;
    }

    private async Task TomarAsync(DbCommand comando, CommandEventData datos, CancellationToken cancellationToken)
    {
        if (datos.CommandSource != CommandSource.SaveChanges || datos.Context is not { } contexto
            || !_porContexto.TryGetValue(contexto, out var guardado) || guardado.Tomadas || guardado.Claves.Count == 0)
            return;

        if (comando.Transaction is null)
            throw new InvalidOperationException(
                "Un guardado que estrena una clave de archivo llegó a su primer comando sin transacción; no se ejecuta.");

        guardado.Tomadas = true;
        foreach (var (tenantId, clave, esLogo) in guardado.Claves)
        {
            if (esLogo && await EsAprovisionamientoAsync(comando, cancellationToken))
                continue;
            // También sin apunte visible. La purga puede estar a punto de publicarlo al anonimizar.
            await RegistroArchivosPendientes.BloquearAsync((CaeManagerDbContext)contexto, tenantId, clave, cancellationToken);
            if (!await QuitarApunteAsync(comando, tenantId, clave, cancellationToken))
                continue;
            // Con la fila ya tomada: antes, un barrido podría estar borrando el archivo en este momento.
            switch (await ConsultarAsync(clave, cancellationToken))
            {
                case DisponibilidadArchivo.Disponible:
                    break;
                case DisponibilidadArchivo.Ausente:
                    throw ArchivoSubidoNoDisponibleException.Ausente();
                default:
                    throw ArchivoSubidoNoDisponibleException.SinComprobar();
            }
        }
    }

    /// <summary>El Tenant va explícito además de la RLS. Devuelve si había apunte.</summary>
    private static async Task<bool> QuitarApunteAsync(DbCommand delLote, Guid tenantId, string clave, CancellationToken cancellationToken)
    {
        await using var comando = EnElLote(delLote, """DELETE FROM "ArchivosPendientesDeReferencia" WHERE "TenantId" = @tenant AND "Clave" = @clave""");
        foreach (var (nombre, valor) in new (string, object)[] { ("tenant", tenantId), ("clave", clave) })
        {
            var parametro = comando.CreateParameter();
            parametro.ParameterName = nombre;
            parametro.Value = valor;
            comando.Parameters.Add(parametro);
        }
        return await comando.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>Se pregunta a la base y no al ámbito: decide el rol con el que de verdad se va a ejecutar.</summary>
    private static async Task<bool> EsAprovisionamientoAsync(DbCommand delLote, CancellationToken cancellationToken)
    {
        await using var comando = EnElLote(delLote, "SELECT current_user::text");
        return await comando.ExecuteScalarAsync(cancellationToken) is "cae_app_aprovisionamiento";
    }

    private static DbCommand EnElLote(DbCommand delLote, string sql)
    {
        var comando = delLote.Connection!.CreateCommand();
        comando.Transaction = delLote.Transaction;
        comando.CommandTimeout = delLote.CommandTimeout;
        comando.CommandText = sql;
        return comando;
    }

    private async Task<DisponibilidadArchivo> ConsultarAsync(string clave, CancellationToken cancellationToken) =>
        servicios.GetService<IFileStorageService>() is { } almacen
            ? await almacen.ConsultarDisponibilidadAsync(clave, cancellationToken)
            : DisponibilidadArchivo.SinComprobar;

    // ── Los finales de un SaveChanges ────────────────────────────────────────

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Terminar(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Terminar(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Terminar(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Terminar(eventData.Context);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => Terminar(eventData.Context);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Terminar(eventData.Context);
        return Task.CompletedTask;
    }

    /// <summary>EF no avisa de un choque de concurrencia por <see cref="SaveChangesFailed"/>, sino por aquí.</summary>
    public override InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result)
    {
        if (!result.IsSuppressed)
            Terminar(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (!result.IsSuppressed)
            Terminar(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void Terminar(DbContext? contexto)
    {
        if (contexto is null || !_porContexto.TryGetValue(contexto, out var guardado))
            return;
        if (guardado.TransaccionPrevia is { } previa)
            contexto.Database.AutoTransactionBehavior = previa;
        _porContexto.Remove(contexto);
    }
}
