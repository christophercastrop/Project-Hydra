using System.Collections.Concurrent;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Outbound.FileStorage;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CaeManager.IntegrationTests.Archivos;

/// <summary>
/// Una base migrada, el tráfico como <c>cae_app_runtime</c> y un almacén en memoria, para probar lo que pasa entre un guardado
/// que estrena un archivo subido y quien borra los que no tienen dueño (issue #2123).
/// </summary>
internal sealed class EscenaDeArchivosApuntados : IAsyncDisposable
{
    private EscenaDeArchivosApuntados(ArnesDeArranqueRuntime arnes, AlmacenEnMemoria almacen) => (Arnes, Almacen) = (arnes, almacen);

    public ArnesDeArranqueRuntime Arnes { get; }
    public AlmacenEnMemoria Almacen { get; }

    public static async Task<EscenaDeArchivosApuntados> CrearAsync(Action<IServiceCollection>? masServicios = null)
    {
        var almacen = new AlmacenEnMemoria();
        return new(await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: servicios =>
        {
            servicios.AddSingleton<IFileStorageService>(almacen);
            servicios.AddSingleton(new ModulosConReferenciasArchivo([ReferenciasArchivoOutbound.NombreDelModulo, ReferenciasArchivoInbound.NombreDelModulo]));
            servicios.AddSingleton<IContribucionReferenciasArchivo, ReferenciasArchivoOutbound>();
            servicios.AddSingleton<IContribucionReferenciasArchivo, ReferenciasArchivoInbound>();
            masServicios?.Invoke(servicios);
        }), almacen);
    }

    public ValueTask DisposeAsync() => Arnes.DisposeAsync();

    public async Task<TenantDePrueba> SembrarTenantAsync(string nombre)
    {
        var tenant = new Tenant(nombre);
        var empresa = new Empresa("Empresa de prueba");
        var tipo = new TipoDocumento("Certificado", 12, true, 1, AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
        await EnElTenantAsync(tenant.Id, async db =>
        {
            db.AddRange(tenant, empresa, tipo);
            await db.SaveChangesAsync();
        });
        return new(tenant.Id, empresa.Id, tipo.Id);
    }

    /// <summary>Un contexto nuevo, con el ámbito de ese Tenant, como el de una operación.</summary>
    public async Task EnElTenantAsync(Guid tenantId, Func<CaeManagerDbContext, Task> trabajo)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        await using var scope = Arnes.Servicios.CreateAsyncScope();
        await trabajo(scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>());
    }

    /// <summary>Sube un archivo: apunte y, si <paramref name="existe"/>, el archivo en el almacén.</summary>
    public async Task<string> SubirAsync(Guid tenantId, int dias = 0, bool existe = true, string? clave = null)
    {
        clave ??= $"{tenantId:N}/{Guid.NewGuid():N}.pdf";
        if (existe)
            Almacen.Existentes.TryAdd(clave, 0);
        await ComoPropietarioAsync(
            """
            INSERT INTO "ArchivosPendientesDeReferencia" ("Id", "Clave", "GuardadoEnUtc", "TenantId")
            VALUES (@id, @clave, now() - make_interval(days => @dias), @tenant);
            """, ("id", Guid.NewGuid()), ("clave", clave), ("dias", dias), ("tenant", tenantId));
        return clave;
    }

    public async Task<bool> ApuntadoAsync(string clave) =>
        await EscalarAsync<long>("""SELECT count(*) FROM "ArchivosPendientesDeReferencia" WHERE "Clave" = @clave;""", ("clave", clave)) == 1;

    public Task<long> DocumentosConAsync(string clave) =>
        EscalarAsync<long>("""SELECT count(*) FROM "Documentos" WHERE "ArchivoUrl" = @clave;""", ("clave", clave));

    public async Task<int> ComoPropietarioAsync(string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(Arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var comando = Comando(conexion, sql, parametros);
        return await comando.ExecuteNonQueryAsync();
    }

    public async Task<T> EscalarAsync<T>(string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(Arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var comando = Comando(conexion, sql, parametros);
        return (T)(await comando.ExecuteScalarAsync())!;
    }

    /// <summary>Espera a que haya alguien parado en un candado de la tabla de apuntes.</summary>
    public async Task EsperarBloqueadoAsync()
    {
        for (var intento = 0; intento < 200; intento++)
        {
            if (await EscalarAsync<long>(
                """
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%ArchivosPendientesDeReferencia%';
                """) > 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Nadie llegó a esperar por la fila del apunte.");
    }

    public static NpgsqlCommand Comando(NpgsqlConnection conexion, string sql, params (string Nombre, object Valor)[] parametros)
    {
        var comando = conexion.CreateCommand();
        comando.CommandText = sql;
        foreach (var (nombre, valor) in parametros)
            comando.Parameters.AddWithValue(nombre, valor);
        return comando;
    }
}

internal sealed record TenantDePrueba(Guid Id, Guid EmpresaId, Guid TipoId)
{
    public Documento Documento(string clave, Guid? tipoId = null) => Domain.Documentos.Documento.DeEmpresa(
        EmpresaId, tipoId ?? TipoId, DiaDeNegocio.Hoy().AddYears(-1), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddMonths(1)), clave);
}

/// <summary>Almacén con solo las claves. Anota lo que se le pregunta y lo que se le pide borrar.</summary>
internal sealed class AlmacenEnMemoria : IFileStorageService
{
    public ConcurrentDictionary<string, byte> Existentes { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<string> Eliminados { get; } = new();
    public ConcurrentQueue<string> Consultados { get; } = new();

    /// <summary>El volumen no responde.</summary>
    public bool Caido { get; set; }

    /// <summary>Se ejecuta justo antes de borrar.</summary>
    public Func<string, Task>? AlEliminar { get; set; }

    public Task<bool> ExisteAsync(string identificador, CancellationToken cancellationToken = default)
    {
        Consultados.Enqueue(identificador);
        return Caido ? throw new IOException("El volumen no responde.") : Task.FromResult(Existentes.ContainsKey(identificador));
    }

    public async Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
    {
        if (AlEliminar is { } antes)
            await antes(identificador);
        if (Caido)
            throw new IOException("El volumen no responde.");
        Eliminados.Enqueue(identificador);
        Existentes.TryRemove(identificador, out _);
    }

    public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
