using System.Collections.Concurrent;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Outbound.FileStorage;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Archivos;

/// <summary>
/// El recuento de archivos sin dueño (issue #2123) como lo hace el servicio de fondo: autenticado como
/// <c>cae_app_runtime</c>, con el ámbito de cada Tenant propietario y sin usuario. Un archivo en uso no se cuenta nunca como
/// suelto, tampoco si su fila está dada de baja, y nada se borra. Cada pasada consulta las catorce columnas, así que un
/// permiso que faltara en cualquiera de sus tablas la haría fallar.
/// </summary>
public class RecuentoArchivosSinDuenoBajoRuntimeTests : IAsyncLifetime
{
    private readonly AlmacenDeClaves _almacen = new();
    private readonly RegistroDeLineas _registro = new();
    private ArnesDeArranqueRuntime _arnes = null!;

    public async Task InitializeAsync() =>
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: servicios =>
        {
            // Lotes de dos: la siembra de cada Tenant obliga a pasar de página.
            servicios.AddSingleton(Options.Create(new RecuentoArchivosSinDuenoOptions { Activo = true, TamanoLote = 2 }));
            servicios.AddSingleton<IFileStorageService>(_almacen);
            servicios.AddSingleton(new ModulosConReferenciasArchivo([ReferenciasArchivoOutbound.NombreDelModulo, ReferenciasArchivoInbound.NombreDelModulo]));
            servicios.AddSingleton<IContribucionReferenciasArchivo, ReferenciasArchivoOutbound>();
            servicios.AddSingleton<IContribucionReferenciasArchivo, ReferenciasArchivoInbound>();
            servicios.AddScoped<RecuentoArchivosSinDueno>();
        });

    public async Task DisposeAsync() => await _arnes.DisposeAsync();

    [Fact]
    public async Task Sin_ambito_o_con_otro_Tenant_el_recuento_falla_antes_de_consultar_el_almacen()
    {
        var propietario = await SembrarTenantAsync("A");
        foreach (var otro in new Guid?[] { null, await SembrarTenantAsync("B") })
        {
            using var ambito = otro is Guid id ? AmbitoTenantExplicito.Establecer(id) : null;
            await using var scope = _arnes.Servicios.CreateAsyncScope();
            var servicios = scope.ServiceProvider;
            var recuento = new RecuentoArchivosSinDueno(servicios.GetRequiredService<CaeManagerDbContext>(), _almacen,
                servicios.GetRequiredService<IOptions<RecuentoArchivosSinDuenoOptions>>(), servicios);
            await FluentActions.Awaiting(() => recuento.ContarAsync(propietario, CancellationToken.None))
                .Should().ThrowAsync<InvalidOperationException>().WithMessage("*ámbito de su Tenant propietario*");
            _almacen.Consultas.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Cuenta_cada_caso_en_su_Tenant_sin_dar_por_suelto_lo_que_esta_en_uso_ni_borrar_nada()
    {
        var a = await SembrarTenantAsync("Tenant A");
        var b = await SembrarTenantAsync("Tenant B");
        // Suelto en el Tenant B: el A no lo ve.
        await ApuntarAsync(b, $"{b:N}/otro-suelto.pdf", horas: 25, existe: true);

        (await ContarAsync(a)).Should().Be(new ResultadoRecuentoArchivos(EnUso: 4, EnUsoSinArchivo: 1, SinDueno: 1, SoloApuntado: 1, VersionAnterior: 0, SoloEnAuditoria: 0));
        (await ContarAsync(b)).Should().Be(new ResultadoRecuentoArchivos(EnUso: 4, EnUsoSinArchivo: 1, SinDueno: 2, SoloApuntado: 1, VersionAnterior: 0, SoloEnAuditoria: 0));

        // Una fila del Tenant B que citara el archivo suelto del A no lo convierte en «en uso»: cada Tenant cuenta lo suyo.
        // El suyo deja de estar en uso y queda solo en la auditoría de su alta.
        await EjecutarComoPropietarioAsync("""UPDATE "Documentos" SET "ArchivoUrl" = @ajena WHERE "ArchivoUrl" = @propia;""",
            ("ajena", $"{a:N}/suelto.pdf"), ("propia", $"{b:N}/vigente.pdf"));
        (await ContarAsync(a)).Should().Be(new ResultadoRecuentoArchivos(EnUso: 4, EnUsoSinArchivo: 1, SinDueno: 1, SoloApuntado: 1, VersionAnterior: 0, SoloEnAuditoria: 0));
        (await ContarAsync(b)).Should().Be(new ResultadoRecuentoArchivos(EnUso: 3, EnUsoSinArchivo: 1, SinDueno: 2, SoloApuntado: 1, VersionAnterior: 0, SoloEnAuditoria: 1));

        (await FilasAsync()).Should().Be(17, "el recuento no quita filas: ocho por Tenant y la de más");
        _almacen.Eliminados.Should().BeEmpty();
    }

    /// <summary>
    /// Cuando una fila cambia de archivo, el anterior solo lo nombra el registro que el interceptor de auditoría dejó de ese
    /// cambio. Si es de un Documento y sigue en el almacén, se consulta desde ahí.
    /// </summary>
    [Fact]
    public async Task El_archivo_anterior_que_solo_nombra_la_auditoria_no_se_cuenta_como_suelto()
    {
        var a = await SembrarTenantAsync("Tenant A");
        var b = await SembrarTenantAsync("Tenant B");
        var (anterior, nuevo) = ($"{a:N}/{Guid.NewGuid():N}.pdf", $"{a:N}/{Guid.NewGuid():N}.pdf");
        using (AmbitoTenantExplicito.Establecer(a))
        {
            await using var scope = _arnes.Servicios.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var documento = await db.Documentos.SingleAsync(d => d.ArchivoUrl == $"{a:N}/vigente.pdf");
            documento.AdjuntarArchivo(anterior);
            await db.SaveChangesAsync();
            documento.AdjuntarArchivo(nuevo);
            await db.SaveChangesAsync();
        }
        await ApuntarAsync(a, anterior, horas: 25, existe: true);
        // La auditoría del Tenant A nombra también un archivo del B: al contar el B no se lee.
        var delB = $"{b:N}/{Guid.NewGuid():N}.pdf";
        await ApuntarAsync(b, delB, horas: 25, existe: true);
        await AuditarAsync(a, "Documento", "DatosAntes", $$"""{"ArchivoUrl":"{{delB}}"}""", Guid.NewGuid(), DateTime.UtcNow);

        // «vigente.pdf» pasa también a estar solo en la auditoría: es el que tenía la fila al empezar.
        (await ContarAsync(a)).Should().Be(new ResultadoRecuentoArchivos(EnUso: 3, EnUsoSinArchivo: 1, SinDueno: 1, SoloApuntado: 1, VersionAnterior: 2, SoloEnAuditoria: 0));
        (await ContarAsync(b)).Should().Be(new ResultadoRecuentoArchivos(EnUso: 4, EnUsoSinArchivo: 1, SinDueno: 2, SoloApuntado: 1, VersionAnterior: 0, SoloEnAuditoria: 0));
        _almacen.Eliminados.Should().BeEmpty();
    }

    /// <summary>
    /// Los dos lados del cambio por separado. Se consulta desde la auditoría lo que un Documento tenía antes de cambiar; lo que
    /// nombra otra entidad, o solo el lado de después, consta pero no se abre.
    /// </summary>
    [Theory]
    [InlineData("Documento", true, 1, 0)]
    [InlineData("Documento", false, 0, 1)]
    [InlineData("PlantillaDocumentoVersion", true, 0, 1)]
    [InlineData("PlantillaDocumentoVersion", false, 0, 1)]
    public async Task Cada_lado_del_registro_cuenta_por_separado_y_solo_se_abre_lo_que_tenia_un_Documento(
        string entidad, bool antes, int versiones, int soloEnAuditoria)
    {
        var a = await SembrarTenantAsync("Tenant A");
        var clave = $"{a:N}/{Guid.NewGuid():N}.pdf";
        await ApuntarAsync(a, clave, horas: 25, existe: true);
        var json = $$"""{"Otra":"{{a:N}}/otro.pdf","ArchivoUrl":"{{clave}}"}""";
        // Dos registros de la misma fecha, en páginas distintas: el segundo es el que nombra el archivo.
        var fecha = DateTime.UtcNow;
        foreach (var (id, contenido) in new[] { (new Guid(1, 0, 0, new byte[8]), "{}"), (new Guid(2, 0, 0, new byte[8]), json) })
            await AuditarAsync(a, entidad, antes ? "DatosAntes" : "DatosDespues", contenido, id, fecha);

        foreach (var tope in new[] { 1, 100 })
            (await ContarAsync(a, tope)).Should().Be(new ResultadoRecuentoArchivos(
                EnUso: 4, EnUsoSinArchivo: 1, SinDueno: 1, SoloApuntado: 1, VersionAnterior: versiones, SoloEnAuditoria: soloEnAuditoria));
    }

    [Fact]
    public async Task El_servicio_de_fondo_recorre_los_Tenants_y_registra_solo_numeros()
    {
        var a = await SembrarTenantAsync("Tenant A");
        var b = await SembrarTenantAsync("Tenant B", suspendido: true);
        var lider = new LiderDeUnCiclo();
        using var servicio = new RecuentoArchivosSinDuenoHostedService(
            _arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), lider,
            _arnes.Servicios.GetRequiredService<IOptions<RecuentoArchivosSinDuenoOptions>>(), _registro);

        await servicio.StartAsync(CancellationToken.None);
        await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromMinutes(1));
        await servicio.StopAsync(CancellationToken.None);

        _registro.Lineas.Should().NotContain(l => l.Contains("Falló"));
        foreach (var tenant in new[] { a, b })
        {
            _registro.Lineas.Should().ContainSingle(l => l.Contains(tenant.ToString()) && l.Contains("5 en uso, 1 sin dueño, 1 apuntados sin archivo, 0 versiones anteriores de un Documento, 0 solo en la auditoría"));
            _registro.Lineas.Should().ContainSingle(l => l.Contains(tenant.ToString()) && l.Contains(", 1 no están en el almacén"));
        }
        var tenants = await TenantsAsync();
        _registro.Lineas.Should().ContainSingle(l => l.Contains($"{tenants} Tenants contados, 0 con fallo"));
        _registro.Lineas.Should().NotContain(l => l.Contains(".pdf") || l.Contains(".png"), "ni claves ni nombres de archivo");
        _almacen.Eliminados.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_el_almacen_de_un_Tenant_sin_responder_ese_Tenant_queda_sin_cifras_y_los_demas_se_cuentan()
    {
        var a = await SembrarTenantAsync("Tenant A");
        var b = await SembrarTenantAsync("Tenant B");
        _almacen.SinResponder = $"{a:N}/";
        var lider = new LiderDeUnCiclo();
        using var servicio = new RecuentoArchivosSinDuenoHostedService(
            _arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), lider,
            _arnes.Servicios.GetRequiredService<IOptions<RecuentoArchivosSinDuenoOptions>>(), _registro);

        await servicio.StartAsync(CancellationToken.None);
        await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromMinutes(1));
        await servicio.StopAsync(CancellationToken.None);

        _registro.Lineas.Where(l => l.Contains(a.ToString())).Should().ContainSingle().Which.Should().StartWith("Falló");
        _registro.Lineas.Should().ContainSingle(l => l.Contains(b.ToString()) && l.Contains("5 en uso, 1 sin dueño"));
        var tenants = await TenantsAsync();
        _registro.Lineas.Should().ContainSingle(l => l.Contains($"{tenants - 1} Tenants contados, 1 con fallo"));
    }

    [Fact]
    public async Task Si_falla_el_primero_se_cuenta_el_segundo_en_su_ambito_y_se_restaura_el_anterior()
    {
        var a = await SembrarTenantAsync("Tenant A");
        var b = await SembrarTenantAsync("Tenant B");
        var consultas = new List<(Guid Propietario, Guid? Ambito)>();
        _almacen.AntesDeConsultar = clave =>
        {
            if (!Guid.TryParseExact(clave.Split('/')[0], "N", out var propietario) || (propietario != a && propietario != b))
                return;
            consultas.Add((propietario, AmbitoTenantExplicito.TenantIdActual));
            // El catálogo no promete un orden. Falla siempre el primero que realmente se consulta.
            if (consultas.Count == 1)
                _almacen.SinResponder = $"{propietario:N}/";
        };
        var previo = Guid.NewGuid();
        using var exterior = AmbitoTenantExplicito.Establecer(previo);
        var lider = new LiderDeUnCiclo();
        using var servicio = new RecuentoArchivosSinDuenoHostedService(
            _arnes.Servicios.GetRequiredService<IServiceScopeFactory>(), lider,
            _arnes.Servicios.GetRequiredService<IOptions<RecuentoArchivosSinDuenoOptions>>(), _registro);

        await servicio.StartAsync(default);
        await lider.CicloTerminado.Task.WaitAsync(TimeSpan.FromMinutes(1));
        await servicio.StopAsync(default);

        consultas.Should().OnlyContain(c => c.Ambito == c.Propietario);
        var orden = consultas.Select(c => c.Propietario).Distinct().ToList();
        orden.Should().BeEquivalentTo(new[] { a, b });
        _registro.Lineas.Should().ContainSingle(l => l.Contains(orden[0].ToString()) && l.StartsWith("Falló", StringComparison.Ordinal));
        _registro.Lineas.Should().ContainSingle(l => l.Contains(orden[1].ToString()) && l.Contains("5 en uso, 1 sin dueño"));
        lider.AmbitoAlVolver.Should().Be(previo);
    }

    /// <summary>
    /// Ocho filas: un Documento, otro dado de baja, un sello y el logotipo, con su archivo; un Documento sin él; un archivo
    /// suelto; una clave apuntada que no llegó a escribirse; y un archivo suelto reciente, que todavía no cuenta.
    /// </summary>
    private async Task<Guid> SembrarTenantAsync(string nombre, bool suspendido = false)
    {
        var tenant = new Tenant(nombre);
        if (suspendido)
            tenant.Suspender();
        string Clave(string archivo) => $"{tenant.Id:N}/{archivo}";
        Guid deBaja;
        using (AmbitoTenantExplicito.Establecer(tenant.Id))
        {
            await using var scope = _arnes.Servicios.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            tenant.EstablecerLogo(Clave("logo.png"), "0123456789abcdef", DateTime.UtcNow);
            var empresa = new Empresa("Empresa de prueba");
            var tipo = new TipoDocumento("Certificado", 12, true, 1, AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
            db.AddRange(tenant, empresa, tipo);
            await db.SaveChangesAsync();
            Documento De(string archivo) => Documento.DeEmpresa(empresa.Id, tipo.Id, DiaDeNegocioDeHoy.AddYears(-1),
                VigenciaDocumento.VenceEl(DiaDeNegocioDeHoy.AddMonths(1)), Clave(archivo));
            var baja = De("baja.pdf");
            deBaja = baja.Id;
            db.AddRange(De("vigente.pdf"), De("perdido.pdf"), baja, new SelloEmpresa(empresa.Id, Clave("sello.png"), DateTime.UtcNow));
            await db.SaveChangesAsync();
        }
        await EjecutarComoPropietarioAsync("""UPDATE "Documentos" SET "EstaEliminado" = true WHERE "Id" = @id;""", ("id", deBaja));

        foreach (var archivo in new[] { "logo.png", "vigente.pdf", "baja.pdf", "sello.png", "suelto.pdf" })
            await ApuntarAsync(tenant.Id, Clave(archivo), horas: 25, existe: true);
        await ApuntarAsync(tenant.Id, Clave("perdido.pdf"), horas: 25, existe: false);
        await ApuntarAsync(tenant.Id, Clave("no-escrito.pdf"), horas: 25, existe: false);
        await ApuntarAsync(tenant.Id, Clave("reciente.pdf"), horas: 23, existe: true);
        return tenant.Id;
    }

    private static DateOnly DiaDeNegocioDeHoy => CaeManager.Domain.Common.DiaDeNegocio.Hoy();

    private Task AuditarAsync(Guid tenant, string entidad, string lado, string json, Guid id, DateTime fecha) =>
        EjecutarComoPropietarioAsync(
            $"""
            INSERT INTO "RegistrosAuditoria" ("Id", "TenantId", "EntidadTipo", "EntidadId", "Accion", "FechaUtc", "{lado}")
            VALUES (@id, @tenant, @entidad, @fila, 'Modificado', @fecha, @json);
            """, ("id", id), ("tenant", tenant), ("entidad", entidad), ("fila", Guid.NewGuid()), ("fecha", fecha), ("json", json));

    private async Task ApuntarAsync(Guid tenant, string clave, int horas, bool existe)
    {
        if (existe)
            _almacen.Existentes.TryAdd(clave, 0);
        await EjecutarComoPropietarioAsync(
            """
            INSERT INTO "ArchivosPendientesDeReferencia" ("Id", "Clave", "GuardadoEnUtc", "TenantId")
            VALUES (@id, @clave, now() - make_interval(hours => @horas), @tenant);
            """, ("id", Guid.NewGuid()), ("clave", clave), ("horas", horas), ("tenant", tenant));
    }

    private async Task<ResultadoRecuentoArchivos> ContarAsync(Guid tenant, int topeEnMemoria = 1)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenant);
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        var servicios = scope.ServiceProvider;
        // Lo mínimo por consulta y en memoria: la auditoría se recorre registro a registro y una vez por página con sueltos.
        // El servicio de fondo prueba los valores de serie.
        var recuento = new RecuentoArchivosSinDueno(servicios.GetRequiredService<CaeManagerDbContext>(), _almacen,
            servicios.GetRequiredService<IOptions<RecuentoArchivosSinDuenoOptions>>(), servicios)
        {
            RegistrosPorConsulta = 1,
            TopeEnMemoria = topeEnMemoria
        };
        return await recuento.ContarAsync(tenant, CancellationToken.None);
    }

    private Task<long> FilasAsync() => ContarFilasAsync("ArchivosPendientesDeReferencia");

    private Task<long> TenantsAsync() => ContarFilasAsync("Tenants");

    private async Task<long> ContarFilasAsync(string tabla)
    {
        await using var conexion = new NpgsqlConnection(_arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var consulta = conexion.CreateCommand();
        consulta.CommandText = $"""SELECT count(*) FROM "{tabla}";""";
        return (long)(await consulta.ExecuteScalarAsync())!;
    }

    private async Task EjecutarComoPropietarioAsync(string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(_arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = sql;
        foreach (var (nombre, valor) in parametros)
            comando.Parameters.AddWithValue(nombre, valor);
        (await comando.ExecuteNonQueryAsync()).Should().Be(1, "control de la siembra");
    }

    private sealed class AlmacenDeClaves : IFileStorageService
    {
        public ConcurrentDictionary<string, byte> Existentes { get; } = new(StringComparer.Ordinal);
        public ConcurrentBag<string> Eliminados { get; } = [];

        /// <summary>Carpeta que no se puede mirar. <see cref="ExisteAsync"/> sigue diciendo que no está, como el almacén de disco.</summary>
        public string? SinResponder { get; set; }
        public Action<string>? AntesDeConsultar { get; set; }

        public ConcurrentBag<string> Consultas { get; } = [];

        private bool Responde(string identificador)
        {
            AntesDeConsultar?.Invoke(identificador);
            Consultas.Add(identificador);
            return SinResponder is null || !identificador.StartsWith(SinResponder, StringComparison.Ordinal);
        }

        public Task<bool> ExisteAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult(Responde(identificador) && Existentes.ContainsKey(identificador));

        public Task<DisponibilidadArchivo> ConsultarDisponibilidadAsync(string identificador, CancellationToken cancellationToken = default) =>
            Task.FromResult(!Responde(identificador) ? DisponibilidadArchivo.SinComprobar
                : Existentes.ContainsKey(identificador) ? DisponibilidadArchivo.Disponible : DisponibilidadArchivo.Ausente);

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Eliminados.Add(identificador);
            return Task.CompletedTask;
        }
    }

    private sealed class RegistroDeLineas : ILogger<RecuentoArchivosSinDuenoHostedService>
    {
        public ConcurrentQueue<string> Lineas { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lineas.Enqueue(formatter(state, exception));
    }

    private sealed class LiderDeUnCiclo : IEleccionLiderService
    {
        public TaskCompletionSource CicloTerminado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Guid? AmbitoAlVolver { get; private set; }

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            try
            {
                await trabajo(cancellationToken);
                AmbitoAlVolver = AmbitoTenantExplicito.TenantIdActual;
                CicloTerminado.TrySetResult();
                return true;
            }
            catch (Exception error)
            {
                CicloTerminado.TrySetException(error);
                throw;
            }
        }
    }
}
