using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Gestiones.Queries.ObtenerGestiones;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace CaeManager.IntegrationTests.Rendimiento;

/// <summary>
/// Medición, no regla: planes de PostgreSQL de las consultas de R-17, R-18 y R-19 del inventario
/// de rendimiento. El SQL que EF manda de verdad (capturado con un <see cref="DbCommandInterceptor"/>)
/// se relanza con <c>EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)</c> y sus parámetros por una conexión
/// de LOGIN como <c>cae_app_runtime</c> con el contexto RLS firmado de producción, precedido de la
/// identidad efectiva. Los planes salen por <see cref="ITestOutputHelper"/> al .trx del bloque, que
/// viaja en su artefacto de cobertura. Solo se afirma la validez del instrumento (rol, RLS activo,
/// Tenant ajeno oculto, sentencia capturada); el plan elegido es el dato. Volumen: dos Tenants
/// propietarios con <see cref="FilasPorTenant"/> filas por tabla, clonadas en SQL desde una
/// plantilla del dominio (columnas de <c>information_schema.columns</c>) y después <c>ANALYZE</c>.
/// </summary>
[Trait("Categoria", "Rendimiento")]
public class PlanesDeConsultaBajoRlsTests(PlanesDeConsultaBajoRlsTests.Escenario escenario, ITestOutputHelper salida)
    : IClassFixture<PlanesDeConsultaBajoRlsTests.Escenario>
{
    /// <summary>Filas por Tenant propietario en cada tabla medida.</summary>
    public const int FilasPorTenant = 20_000;

    /// <summary>
    /// Control del instrumento: la conexión de medida es <c>cae_app_runtime</c>, sin BYPASSRLS, con
    /// RLS activo, y solo ve las filas del Tenant de la sesión; el propietario las ve todas.
    /// </summary>
    [Fact]
    public async Task El_instrumento_mide_como_cae_app_runtime_con_RLS_activo()
    {
        await using var runtime = escenario.ContextoRuntime();
        await runtime.Database.OpenConnectionAsync();
        var conexion = (NpgsqlConnection)runtime.Database.GetDbConnection();

        var identidad = await Identidad.LeerAsync(conexion, "Trabajadores");
        var visibles = await ContarAsync(conexion, "Trabajadores");

        await using var propietaria = new NpgsqlConnection(escenario.CadenaPropietaria);
        await propietaria.OpenAsync();
        var todas = await ContarAsync(propietaria, "Trabajadores");

        salida.WriteLine($"Siembra: {escenario.DuracionSiembra.TotalSeconds:F1} s · {identidad}");
        salida.WriteLine($"Trabajadores visibles como runtime: {visibles} · como propietario: {todas}");

        identidad.Usuario.Should().Be("cae_app_runtime");
        identidad.BypassRls.Should().BeFalse();
        identidad.RlsActivo.Should().BeTrue();
        visibles.Should().Be((FilasPorTenant + 1L, 0L), "RLS deja ver solo el Tenant de la sesión: sus clones y su plantilla");
        todas.Should().Be((FilasPorTenant + 1L, FilasPorTenant + 1L), "control positivo: las filas del Tenant ajeno existen");
    }

    /// <summary>
    /// R-19: búsqueda sin acentos del listado de Trabajadores. Tres planes del mismo SQL: bajo RLS,
    /// bajo RLS con <c>enable_seqscan = off</c> (¿puede usar el índice trigram, aunque no le
    /// convenga?) y como propietario sin RLS (¿lo usa cuando nada se lo impide?).
    /// </summary>
    [Fact]
    public async Task R19_busqueda_de_Trabajadores_por_texto_de_busqueda()
    {
        var comandos = await CapturarAsync(contexto =>
        {
            var alcance = new AlcanceDatosServiceFalso();
            var handler = new ObtenerTrabajadoresQueryHandler(
                contexto, contexto, contexto, contexto, alcance, new CalculoEstadoDocumentalService(contexto, contexto, contexto),
                contexto, contexto, RequisitosObligatoriosDePrueba.Servicio(contexto, alcance));
            // Como la pantalla /trabajadores (Trabajadores.razor.cs): con desglose y recuentos por estado.
            return handler.Handle(
                new ObtenerTrabajadoresQuery("garcia", ConDesgloseDocumental: true, ConRecuentosPorEstado: true), CancellationToken.None);
        });

        var medidos = comandos.Where(c => c.Sql.Contains(TextoDeBusqueda.FuncionSqlTexto, StringComparison.Ordinal)).ToList();
        await ExplicarAsync("R-19 Trabajadores · búsqueda «garcia»", "Trabajadores", medidos, sinSeqScan: true, comoPropietario: true);
    }

    /// <summary>R-17: la consulta que el servicio de avisos de conversaciones Críticas lanza cada minuto y por Tenant.</summary>
    [Fact]
    public async Task R17_avisos_de_conversaciones_criticas_pendientes()
    {
        List<ComandoCapturado> comandos;
        using (AmbitoTenantExplicito.Establecer(escenario.TenantSesion))
        {
            // Misma consulta y mismo contexto RLS que AvisosConversacionesCriticasHostedService.ProcesarAsync:
            // ámbito de Tenant explícito, sin usuario ni Tenant de origen.
            comandos = await CapturarAsync(contexto => contexto.Conversaciones
                .Where(c => c.AvisoCriticaPendienteId != null).Select(c => new { c.Id, EventoId = c.AvisoCriticaPendienteId!.Value })
                .ToListAsync(CancellationToken.None), sinUsuario: true);

            await ExplicarAsync("R-17 Conversaciones · AvisoCriticaPendienteId IS NOT NULL", "Conversaciones", comandos,
                exigirPaginaYRecuento: false, sinUsuario: true);
        }
    }

    /// <summary>R-18: bandeja de Conversaciones, ordenada por la fecha del último mensaje.</summary>
    [Fact]
    public async Task R18_listado_de_Conversaciones_por_fecha_del_ultimo_mensaje()
    {
        var comandos = await CapturarAsync(contexto =>
        {
            var handler = new ObtenerConversacionesQueryHandler(contexto, contexto, contexto, contexto, contexto, contexto,
                new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(Guid.NewGuid(), rol: "GestorCae", tenantOrigenId: escenario.TenantSesion),
                new TenantFijo(escenario.TenantSesion), LecturaConVisibilidadPruebas.Sobre(contexto));
            return handler.Handle(new ObtenerConversacionesQuery(), CancellationToken.None);
        });

        await ExplicarAsync("R-18 Conversaciones · orden FechaUltimoMensajeUtc", "Conversaciones",
            comandos.Where(c => c.Sql.Contains("FROM \"Conversaciones\"", StringComparison.Ordinal) && EsPaginaOCuenta(c)).ToList());
    }

    /// <summary>R-18: listado de Gestiones, orden por defecto y filtrado por Estado.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(EstadoGestion.Pendiente)]
    public async Task R18_listado_de_Gestiones(EstadoGestion? estado)
    {
        var comandos = await CapturarAsync(contexto =>
            new ObtenerGestionesQueryHandler(contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso())
                .Handle(new ObtenerGestionesQuery(null, estado, null, ConRecuentosPorEstado: true), CancellationToken.None));

        await ExplicarAsync($"R-18 Gestiones · orden CreadoEnUtc · Estado={estado?.ToString() ?? "todos"}", "Gestiones",
            comandos.Where(c => c.Sql.Contains("FROM \"Gestiones\"", StringComparison.Ordinal) && EsPaginaOCuenta(c)).ToList());
    }

    /// <summary>R-18: listado de Trabajadores con su orden por defecto (Apellidos, Nombre).</summary>
    [Fact]
    public async Task R18_listado_de_Trabajadores_por_Apellidos_y_Nombre()
    {
        var comandos = await CapturarAsync(contexto =>
        {
            var alcance = new AlcanceDatosServiceFalso();
            var handler = new ObtenerTrabajadoresQueryHandler(
                contexto, contexto, contexto, contexto, alcance, new CalculoEstadoDocumentalService(contexto, contexto, contexto),
                contexto, contexto, RequisitosObligatoriosDePrueba.Servicio(contexto, alcance));
            return handler.Handle(
                new ObtenerTrabajadoresQuery(null, ConDesgloseDocumental: true, ConRecuentosPorEstado: true), CancellationToken.None);
        });

        await ExplicarAsync("R-18 Trabajadores · orden Apellidos, Nombre", "Trabajadores",
            comandos.Where(c => c.Sql.Contains("FROM \"Trabajadores\"", StringComparison.Ordinal) && EsPaginaOCuenta(c)).ToList());
    }

    /// <summary>R-18: listado de Documentos ordenado por vencimiento.</summary>
    [Fact]
    public async Task R18_listado_de_Documentos_por_vencimiento()
    {
        var comandos = await CapturarAsync(contexto =>
            new ObtenerDocumentosQueryHandler(contexto, contexto, contexto, contexto, contexto, contexto, contexto,
                    new AlcanceDatosServiceFalso(), contexto, contexto)
                .Handle(new ObtenerDocumentosQuery(null, null, null, OrdenarPor: nameof(DocumentoListaDto.FechaVencimiento), ConRecuentosPorEstado: true), CancellationToken.None));

        await ExplicarAsync("R-18 Documentos · orden FechaVencimiento", "Documentos",
            comandos.Where(c => c.Sql.Contains("\"Documentos\"", StringComparison.Ordinal) && EsPaginaOCuenta(c)).ToList());
    }

    // ------------------------------------------------------------------ Instrumento

    private static bool EsPagina(ComandoCapturado comando) => comando.Sql.Contains("LIMIT", StringComparison.Ordinal);

    /// <summary>
    /// La página (<c>LIMIT</c>) o el recuento del listado (<c>count(*)</c>, o el <c>GROUP BY</c> de los recuentos
    /// por estado): las sentencias que recorren el conjunto filtrado entero.
    /// </summary>
    private static bool EsPaginaOCuenta(ComandoCapturado comando) =>
        EsPagina(comando) || comando.Sql.Contains("count(*)", StringComparison.Ordinal)
        || comando.Sql.Contains("GROUP BY", StringComparison.Ordinal);

    /// <summary>Ejecuta la consulta bajo RLS con un interceptor que guarda cada sentencia con sus parámetros.</summary>
    private async Task<List<ComandoCapturado>> CapturarAsync<T>(Func<CaeManagerDbContext, Task<T>> consulta, bool sinUsuario = false)
    {
        var captura = new CapturaDeComandos();
        await using var contexto = escenario.ContextoRuntime(captura, sinUsuario);
        await consulta(contexto);
        captura.Comandos.Should().NotBeEmpty("la consulta medida tiene que haber llegado a PostgreSQL");
        return captura.Comandos;
    }

    private async Task ExplicarAsync(
        string medida, string tabla, IReadOnlyList<ComandoCapturado> comandos, bool sinSeqScan = false, bool comoPropietario = false,
        bool exigirPaginaYRecuento = true, bool sinUsuario = false)
    {
        comandos.Should().NotBeEmpty($"«{medida}» tiene que haber capturado la sentencia que mide");
        if (exigirPaginaYRecuento)
        {
            comandos.Should().Contain(c => EsPagina(c), $"«{medida}» tiene que medir la página del listado");
            comandos.Should().Contain(c => !EsPagina(c), $"«{medida}» tiene que medir también el recuento del listado");
        }

        var informe = new StringBuilder();
        informe.AppendLine($"=== PLAN {medida} ===");

        await using var runtime = escenario.ContextoRuntime(sinUsuario: sinUsuario);
        await runtime.Database.OpenConnectionAsync();
        var conexion = (NpgsqlConnection)runtime.Database.GetDbConnection();
        var identidad = await Identidad.LeerAsync(conexion, tabla);
        identidad.Usuario.Should().Be("cae_app_runtime");
        identidad.RlsActivo.Should().BeTrue();
        var visibles = await ContarAsync(conexion, tabla);
        visibles.Should().Be((FilasPorTenant + 1L, 0L), "la conexión de medida tiene que ver, bajo RLS, las filas del Tenant de la sesión y solo esas");
        informe.AppendLine($"Identidad: {identidad} · filas visibles de {tabla}: {visibles.DelTenant}");

        for (var i = 0; i < comandos.Count; i++)
        {
            var exigirFilas = EsPagina(comandos[i]) || !exigirPaginaYRecuento;
            informe.AppendLine($"--- Sentencia {i + 1} de {comandos.Count}");
            informe.AppendLine(comandos[i].Sql);
            informe.AppendLine($"--- Bajo RLS como {identidad.Usuario}");
            informe.Append(await PlanAsync(conexion, comandos[i], exigirFilas: exigirFilas));

            if (sinSeqScan)
            {
                await using var transaccion = await conexion.BeginTransactionAsync();
                await using (var ajuste = new NpgsqlCommand("SET LOCAL enable_seqscan = off", conexion, transaccion))
                    await ajuste.ExecuteNonQueryAsync();
                informe.AppendLine($"--- Bajo RLS como {identidad.Usuario} con enable_seqscan = off");
                informe.Append(await PlanAsync(conexion, comandos[i], transaccion, exigirFilas));
                await transaccion.RollbackAsync();
            }

            if (comoPropietario)
            {
                await using var propietaria = new NpgsqlConnection(escenario.CadenaPropietaria);
                await propietaria.OpenAsync();
                informe.AppendLine($"--- Control sin RLS: {await Identidad.LeerAsync(propietaria, tabla)}");
                informe.Append(await PlanAsync(propietaria, comandos[i]));
            }
        }

        salida.WriteLine(informe.ToString());
    }

    private static async Task<string> PlanAsync(
        NpgsqlConnection conexion, ComandoCapturado comando, NpgsqlTransaction? transaccion = null, bool exigirFilas = false)
    {
        await using var explicar = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + comando.Sql, conexion, transaccion);
        foreach (var parametro in comando.Parametros)
            explicar.Parameters.Add(parametro.Clone());
        var json = Convert.ToString(await explicar.ExecuteScalarAsync())!;
        var resumen = ResumenDePlan.Desde(json);
        resumen.Should().NotBeNullOrWhiteSpace();
        // Un plan sobre cero filas también tiene resumen: la siembra garantiza resultados en estas sentencias.
        if (exigirFilas)
            FilasDeLaRaiz(json).Should().BeGreaterThan(0, "la sentencia medida tiene que trabajar sobre la población sembrada");
        return resumen + "JSON: " + json.ReplaceLineEndings(" ") + Environment.NewLine;
    }

    /// <summary>
    /// Filas visibles de la tabla, separadas por Tenant: con dos Tenants del mismo tamaño, el total solo no
    /// distingue «veo el Tenant de la sesión» de «veo el ajeno».
    /// </summary>
    private async Task<(long DelTenant, long Ajenas)> ContarAsync(NpgsqlConnection conexion, string tabla)
    {
        await using var comando = new NpgsqlCommand(
            $"SELECT count(*) FILTER (WHERE \"TenantId\" = @tenant), count(*) FILTER (WHERE \"TenantId\" <> @tenant) FROM public.\"{tabla}\"",
            conexion);
        comando.Parameters.AddWithValue("tenant", escenario.TenantSesion);
        await using var lector = await comando.ExecuteReaderAsync();
        await lector.ReadAsync();
        return (lector.GetInt64(0), lector.GetInt64(1));
    }

    /// <summary>Filas que devolvió la raíz del plan (PostgreSQL 18 las da con decimales).</summary>
    private static double FilasDeLaRaiz(string json)
    {
        using var documento = JsonDocument.Parse(json);
        return documento.RootElement[0].GetProperty("Plan").GetProperty("Actual Rows").GetDouble();
    }

    public sealed record ComandoCapturado(string Sql, IReadOnlyList<NpgsqlParameter> Parametros);

    private sealed class CapturaDeComandos : DbCommandInterceptor
    {
        public List<ComandoCapturado> Comandos { get; } = [];

        // Solo las variantes asíncronas: todo lo medido se ejecuta con ToListAsync/CountAsync.
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Guardar(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Guardar(command);
            return ValueTask.FromResult(result);
        }

        private void Guardar(DbCommand comando) => Comandos.Add(new ComandoCapturado(
            comando.CommandText, comando.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToList()));
    }

    private sealed record Identidad(string Usuario, bool BypassRls, bool RlsActivo, string Version)
    {
        public static async Task<Identidad> LeerAsync(NpgsqlConnection conexion, string tabla)
        {
            await using var comando = new NpgsqlCommand(
                """
                SELECT current_user::text, r.rolbypassrls, row_security_active(@tabla), current_setting('server_version')
                FROM pg_roles r WHERE r.rolname = current_user
                """, conexion);
            comando.Parameters.AddWithValue("tabla", $"public.\"{tabla}\"");
            await using var lector = await comando.ExecuteReaderAsync();
            (await lector.ReadAsync()).Should().BeTrue();
            return new Identidad(lector.GetString(0), lector.GetBoolean(1), lector.GetBoolean(2), lector.GetString(3));
        }

        public override string ToString() =>
            $"current_user={Usuario} rolbypassrls={BypassRls} row_security_active={RlsActivo} server_version={Version}";
    }

    /// <summary>Una línea por nodo del plan: tipo, relación, índice, filas reales y buffers.</summary>
    private static class ResumenDePlan
    {
        public static string Desde(string json)
        {
            using var documento = JsonDocument.Parse(json);
            var raiz = documento.RootElement[0];
            var plan = raiz.GetProperty("Plan");
            var texto = new StringBuilder();
            texto.AppendLine(
                $"Execution Time: {raiz.GetProperty("Execution Time").GetDouble():F3} ms · Planning Time: {raiz.GetProperty("Planning Time").GetDouble():F3} ms · " +
                $"Buffers (raíz): shared hit={Entero(plan, "Shared Hit Blocks")} read={Entero(plan, "Shared Read Blocks")}");
            Nodo(plan, 0, texto);
            return texto.ToString();
        }

        private static void Nodo(JsonElement nodo, int nivel, StringBuilder texto)
        {
            texto.Append(new string(' ', 2 * nivel)).Append("-> ").Append(nodo.GetProperty("Node Type").GetString());
            foreach (var clave in new[] { "Relation Name", "Index Name", "Sort Key", "Sort Method", "Filter", "Index Cond", "Recheck Cond" })
                if (nodo.TryGetProperty(clave, out var valor))
                    texto.Append($" [{clave}: {Recortar(valor.ToString())}]");
            texto.Append($" rows={Entero(nodo, "Actual Rows")} loops={Entero(nodo, "Actual Loops")}");
            if (nodo.TryGetProperty("Rows Removed by Filter", out var quitadas))
                texto.Append($" removed_by_filter={quitadas}");
            texto.AppendLine($" hit={Entero(nodo, "Shared Hit Blocks")} read={Entero(nodo, "Shared Read Blocks")}");
            if (nodo.TryGetProperty("Plans", out var hijos))
                foreach (var hijo in hijos.EnumerateArray())
                    Nodo(hijo, nivel + 1, texto);
        }

        private static string Entero(JsonElement nodo, string clave) =>
            nodo.TryGetProperty(clave, out var valor) ? valor.ToString() : "-";

        private static string Recortar(string texto) => texto.Length <= 200 ? texto : texto[..200] + "…";
    }

    // --------------------------------------------------------------------- Escenario

    /// <summary>Una base para toda la clase: los tests solo leen.</summary>
    public sealed class Escenario : IAsyncLifetime
    {
        private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();

        public string CadenaPropietaria => _cadenaConexion;
        public Guid TenantSesion { get; private set; }
        public TimeSpan DuracionSiembra { get; private set; }

        public async Task InitializeAsync()
        {
            var cronometro = Stopwatch.StartNew();
            var tenantPorAmbito = new TenantPorAmbito();
            var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
                .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
                .Options;
            await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantPorAmbito);
            await propietario.Database.MigrateAsync();

            var tenantSesion = new Tenant("Tenant propietario de la sesión");
            var tenantAjeno = new Tenant("Tenant propietario ajeno");
            propietario.Tenants.AddRange(tenantSesion, tenantAjeno);
            await propietario.SaveChangesAsync();
            TenantSesion = tenantSesion.Id;

            var plantillas = new[]
            {
                await SembrarPlantillasAsync(propietario, tenantSesion.Id),
                await SembrarPlantillasAsync(propietario, tenantAjeno.Id),
            };

            await using var conexion = new NpgsqlConnection(_cadenaConexion);
            await conexion.OpenAsync();
            // El disparador del número de ticket haría 20 000 UPSERT sobre la misma fila del contador en una
            // transacción; en esta base de un solo uso se apaga durante la siembra y el número se clona único.
            await EjecutarAsync(conexion, "ALTER TABLE public.\"Conversaciones\" DISABLE TRIGGER asignar_numero_ticket_conversacion");
            foreach (var p in plantillas)
                await ClonarAsync(conexion, p, DiaDeNegocio.Hoy());
            await EjecutarAsync(conexion, "ALTER TABLE public.\"Conversaciones\" ENABLE TRIGGER asignar_numero_ticket_conversacion");

            // VACUUM además de ANALYZE: mapa de visibilidad al día, como una tabla en régimen estable.
            await EjecutarAsync(conexion,
                "VACUUM (ANALYZE) public.\"Trabajadores\", public.\"Documentos\", public.\"Gestiones\", public.\"Conversaciones\"");

            DuracionSiembra = cronometro.Elapsed;
        }

        public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

        private static async Task EjecutarAsync(NpgsqlConnection conexion, string sql)
        {
            await using var comando = new NpgsqlCommand(sql, conexion) { CommandTimeout = 120 };
            await comando.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// Contexto de lectura como <c>cae_app_runtime</c>, con el Tenant de la sesión y RLS de producción.
        /// <paramref name="sinUsuario"/>: como un servicio de fondo, sin usuario ni Tenant de origen.
        /// </summary>
        public CaeManagerDbContext ContextoRuntime(IInterceptor? captura = null, bool sinUsuario = false)
        {
            var tenantDeLaPeticion = new TenantDeLaPeticion(TenantSesion);
            var usuario = sinUsuario ? new CurrentUserServiceFalso() : new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: TenantSesion);
            IInterceptor[] adicionales = captura is null ? [] : [captura];
            var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
                .AddInterceptors(new IInterceptor[]
                {
                    new TenantSelladoInterceptor(tenantDeLaPeticion),
                    new TenantRlsConnectionInterceptor(tenantDeLaPeticion, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                }.Concat(adicionales))
                .Options;
            return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantDeLaPeticion);
        }

        private sealed record Plantillas(Guid TenantId, Guid TrabajadorId, Guid DocumentoId, Guid GestionId, Guid ConversacionId);

        private static async Task<Plantillas> SembrarPlantillasAsync(CaeManagerDbContext propietario, Guid tenantId)
        {
            using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
            var hoy = DiaDeNegocio.Hoy();

            propietario.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
            var tipo = new TipoDocumento(
                "Formación específica de riesgo eléctrico", null, aplicaVencimientoAutomatico: false, 1,
                AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
            var cliente = Empresa.CrearComoCliente("Cliente empresarial de medida S.A.", "B12345674", false, null, null);
            var empresa = new Empresa("Empresa de medida S.L.", "B10380186");
            propietario.TiposDocumento.Add(tipo);
            propietario.Empresas.AddRange(cliente, empresa);
            await propietario.SaveChangesAsync();

            var centro = new Centro(cliente.Id, empresa.Id, "Centro de medida", "MEDIDA");
            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Plantilla", "Plantilla", "00000000T");
            propietario.Centros.Add(centro);
            propietario.Trabajadores.Add(trabajador);
            await propietario.SaveChangesAsync();

            var documento = Documento.DeTrabajador(trabajador.Id, tipo.Id, hoy.AddDays(-5), VigenciaDocumento.VenceEl(hoy.AddYears(1)));
            var gestion = new Gestion(trabajador.Id, centro.Id, tipo.Id);
            var conversacion = new Conversacion("Plantilla de medida");
            propietario.Documentos.Add(documento);
            propietario.Gestiones.Add(gestion);
            propietario.Conversaciones.Add(conversacion);
            await propietario.SaveChangesAsync();

            return new Plantillas(tenantId, trabajador.Id, documento.Id, gestion.Id, conversacion.Id);
        }

        private static async Task ClonarAsync(NpgsqlConnection conexion, Plantillas p, DateOnly hoy)
        {
            // Nombres variados; uno de cada 50 apellidos lleva «García» (la búsqueda de R-19 devuelve un 2 %).
            await ClonarFilaAsync(conexion, "Trabajadores", p.TrabajadorId, new Dictionary<string, string>
            {
                ["Nombre"] = "(ARRAY['José','María','Ana','Luis','Íñigo','Lucía','Raúl','Nuria'])[1 + g % 8] || ' ' || (g % 97)",
                ["Apellidos"] = "CASE WHEN g % 50 = 0 THEN 'García ' ELSE 'Apellido ' END || md5(g::text)",
                ["Dni"] = "lpad(g::text, 8, '0') || chr(65 + g % 26)",
            });

            // Las hijas se reparten entre los Trabajadores clonados de su Tenant (sin la plantilla).
            var trabajadores =
                $"""WITH t AS (SELECT array_agg("Id" ORDER BY "Id") AS ids FROM public."Trabajadores" WHERE "TenantId" = '{p.TenantId}' AND "Id" <> '{p.TrabajadorId}') """;
            const string trabajadorAleatorio = "t.ids[1 + g % cardinality(t.ids)]";

            await ClonarFilaAsync(conexion, "Documentos", p.DocumentoId, new Dictionary<string, string>
            {
                ["TrabajadorId"] = trabajadorAleatorio,
                // El día de negocio de la aplicación, no el del servidor: vencidos, en rojo, en ámbar y vigentes.
                ["FechaVencimiento"] = $"DATE '{hoy:yyyy-MM-dd}' + (g % 900 - 200)",
            }, trabajadores, "t");

            await ClonarFilaAsync(conexion, "Gestiones", p.GestionId, new Dictionary<string, string>
            {
                ["TrabajadorId"] = trabajadorAleatorio,
                ["Estado"] = "CASE WHEN g % 5 = 0 THEN 0 ELSE 1 END",
                ["CreadoEnUtc"] = "now() - g * interval '7 minutes'",
            }, trabajadores, "t");

            // Uno de cada 500 hilos con aviso de Crítica pendiente: la cola de R-17 es poca cosa en reposo.
            await ClonarFilaAsync(conexion, "Conversaciones", p.ConversacionId, new Dictionary<string, string>
            {
                ["Asunto"] = "'Asunto de medida ' || g",
                ["FechaUltimoMensajeUtc"] = "now() - g * interval '3 minutes'",
                ["AvisoCriticaPendienteId"] = "CASE WHEN g % 500 = 0 THEN gen_random_uuid() END",
                // Sin buzón, como la plantilla: está en un índice único sin ser clave ajena y se inventaría uno.
                ["ConexionIntegracionId"] = "NULL",
            });
        }

        /// <summary>
        /// Clona <see cref="FilasPorTenant"/> veces la fila plantilla. Las columnas salen de
        /// <c>information_schema.columns</c>; <c>Id</c> es nuevo, las columnas de un índice único
        /// que no son clave ajena se hacen únicas por copia, y el resto copia la plantilla salvo
        /// las sustituciones. Una sustitución sobre una columna que no existe falla, en vez de
        /// sembrar en silencio otra distribución.
        /// </summary>
        private static async Task ClonarFilaAsync(
            NpgsqlConnection conexion, string tabla, Guid plantillaId, IReadOnlyDictionary<string, string> sustituciones,
            string prefijo = "", string? alias = null)
        {
            var columnas = new List<(string Nombre, string Tipo, int? Longitud)>();
            await using (var leer = new NpgsqlCommand(
                """
                SELECT column_name::text, data_type::text, character_maximum_length::int
                FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = @tabla AND is_generated = 'NEVER' AND is_identity = 'NO'
                ORDER BY ordinal_position
                """, conexion))
            {
                leer.Parameters.AddWithValue("tabla", tabla);
                await using var lector = await leer.ExecuteReaderAsync();
                while (await lector.ReadAsync())
                    columnas.Add((lector.GetString(0), lector.GetString(1), lector.IsDBNull(2) ? null : lector.GetInt32(2)));
            }

            var unicas = new HashSet<string>();
            await using (var leer = new NpgsqlCommand(
                """
                SELECT DISTINCT a.attname::text
                FROM pg_index i
                JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY (i.indkey)
                WHERE i.indrelid = format('public.%I', @tabla)::regclass AND i.indisunique AND NOT i.indisprimary
                  AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conrelid = i.indrelid AND c.contype = 'f' AND a.attnum = ANY (c.conkey))
                """, conexion))
            {
                leer.Parameters.AddWithValue("tabla", tabla);
                await using var lector = await leer.ExecuteReaderAsync();
                while (await lector.ReadAsync())
                    unicas.Add(lector.GetString(0));
            }

            var desconocidas = sustituciones.Keys.Except(columnas.Select(c => c.Nombre)).ToList();
            desconocidas.Should().BeEmpty($"las sustituciones de la siembra de {tabla} tienen que nombrar columnas que existan");

            string Expresion((string Nombre, string Tipo, int? Longitud) c) =>
                sustituciones.TryGetValue(c.Nombre, out var sustitucion) ? sustitucion
                : c.Nombre == "Id" ? "gen_random_uuid()"
                : c.Nombre == "TenantId" || !unicas.Contains(c.Nombre) ? $"p.\"{c.Nombre}\""
                : c.Tipo switch
                {
                    "text" => $"p.\"{c.Nombre}\" || '-' || g",
                    "character varying" when c.Longitud is { } maximo => $"left(p.\"{c.Nombre}\", {Math.Max(maximo - 8, 0)}) || '-' || g",
                    "character varying" => $"p.\"{c.Nombre}\" || '-' || g",
                    "integer" or "bigint" or "smallint" => $"p.\"{c.Nombre}\" + g",
                    "uuid" => "gen_random_uuid()",
                    _ => $"p.\"{c.Nombre}\"",
                };

            var lista = string.Join(", ", columnas.Select(c => $"\"{c.Nombre}\""));
            var valores = string.Join(", ", columnas.Select(Expresion));
            var union = alias is null ? string.Empty : $" CROSS JOIN {alias}";
            await using var insertar = new NpgsqlCommand(
                $"""
                {prefijo}INSERT INTO public."{tabla}" ({lista})
                SELECT {valores}
                FROM public."{tabla}" AS p CROSS JOIN generate_series(1, @copias) AS g{union}
                WHERE p."Id" = @plantilla
                """, conexion);
            insertar.CommandTimeout = 120;
            insertar.Parameters.AddWithValue("copias", FilasPorTenant);
            insertar.Parameters.AddWithValue("plantilla", plantillaId);
            (await insertar.ExecuteNonQueryAsync()).Should().Be(FilasPorTenant, $"la siembra de {tabla} clona la plantilla");
        }
    }

    private sealed class TenantPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    /// <summary>Como el <c>TenantActual</c> real: primero el ámbito explícito, luego el Tenant de la sesión.</summary>
    private sealed class TenantDeLaPeticion(Guid tenantDeLaSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeLaSesion;
    }

    private sealed class TenantFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
