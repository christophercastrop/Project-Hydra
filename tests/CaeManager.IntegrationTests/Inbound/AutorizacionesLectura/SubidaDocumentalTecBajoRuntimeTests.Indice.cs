using System.Data;
using CaeManager.Application.Common;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// <c>app_inbound_documentos_para_indice</c> bajo <c>cae_app_runtime</c>: qué entrega a Sistema en el ámbito del Tenant TCE, a
/// quién se lo niega y qué traza deja en el Tenant TEC. Tal como se despliega, ningún rol de aplicación puede ejecutarla: las
/// pruebas de sus reglas conceden <c>EXECUTE</c> solo en su propia base, que cada prueba crea y borra
/// (<see cref="FuncionesInboundSinConsumidorDePrueba"/>).
/// </summary>
public partial class SubidaDocumentalTecBajoRuntimeTests
{
    private const string FirmaDelIndice = "public.app_inbound_documentos_para_indice(uuid)";
    private const string SinContextoDeSistema = "Se requiere el contexto firmado de Sistema del Tenant TCE.";

    [Fact]
    public async Task Tal_como_se_despliega_ni_Sistema_con_el_rol_de_la_aplicacion_puede_ejecutarla()
    {
        await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var contrato = await ContratoDeTceAsync();

        await DenegarIndiceAsync(() => LeerComoSistemaAsync(Tce, contrato, conceder: false), "42501", "permission denied for function");
        await using (var persona = Runtime(Tce))
            await DenegarIndiceAsync(() => LeerParaIndiceAsync(persona, contrato), "42501", "permission denied for function");

        await using var conexion = new NpgsqlConnection(Cadena);
        await conexion.OpenAsync();
        foreach (var rol in new[] { "public", "cae_app_runtime", "cae_app_soporte", "cae_app_aprovisionamiento" })
        {
            await using var orden = new NpgsqlCommand("SELECT has_function_privilege(@rol, @firma, 'EXECUTE')", conexion);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("firma", FirmaDelIndice);
            (await orden.ExecuteScalarAsync()).Should().Be(false, rol);
        }
    }

    [Fact]
    public async Task Sistema_del_Tenant_TCE_lee_solo_los_metadatos_del_indice_y_deja_una_traza_sin_usuario()
    {
        var evento = await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();
        await using var tec = Runtime(Tec);
        var original = await tec.Documentos.AsNoTracking().SingleAsync();

        var filas = await LeerComoSistemaAsync(Tce, contrato);

        var fila = filas.Should().ContainSingle().Subject;
        (fila.DocumentoId, fila.TrabajadorId, fila.TipoDocumentoNombre, fila.SubidoUtc).Should().Be(
            ((Guid?)evento.AgregadoId, original.TrabajadorId, "Formación PRL", (DateTime?)original.CreadoEnUtc));
        var traza = await tec.AccesosLecturaInbound.AsNoTracking().SingleAsync();
        (traza.TenantId, traza.TenantLectorId, traza.ContratoAccesoId, traza.Tipo).Should().Be(
            (Tec.Id, Tce.Id, contrato, TipoAccesoLecturaInbound.IndicePendientes));
        (traza.UsuarioId, traza.TenantOrigenLectorId, traza.DocumentoId, traza.AutorizacionId).Should().Be(
            ((Guid?)null, (Guid?)null, (Guid?)null, (Guid?)null));
        traza.ConsentimientoId.Should().Be((await tec.ConsentimientosLecturaDocumental.SingleAsync()).Id);
        await using var tce = Runtime(Tce);
        (await tce.AccesosLecturaInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse("la traza es del Tenant propietario del dato");
    }

    [Fact]
    public async Task Las_columnas_que_entrega_la_lectura_del_indice_son_una_lista_cerrada()
    {
        await using var tce = Runtime(Tce);
        (await tce.Database.SqlQuery<string>($"""
            SELECT pg_get_function_result('public.app_inbound_documentos_para_indice(uuid)'::regprocedure) AS "Value"
            """).SingleAsync()).Should().Be(
            """TABLE("DocumentoId" uuid, "TrabajadorId" uuid, "TipoDocumentoNombre" text, "SubidoUtc" timestamp with time zone)""");
    }

    [Fact]
    public async Task Una_persona_un_proceso_sin_ambito_o_una_conexion_sin_firma_no_leen_para_el_indice()
    {
        await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();
        await ConcederIndiceAsync();

        await using (var persona = Runtime(Tce))
            await DenegarIndiceAsync(() => LeerParaIndiceAsync(persona, contrato), "42501", SinContextoDeSistema);
        // La misma persona, aunque su operación abra un ámbito explícito, sigue siendo una persona.
        using (AmbitoTenantExplicito.Establecer(Tce.Id))
        {
            await using var conAmbito = Aplicacion(Tce);
            await using var ambito = conAmbito.CreateAsyncScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            await DenegarIndiceAsync(() => LeerParaIndiceAsync(db, contrato), "42501", SinContextoDeSistema);
        }
        await using (var sistema = Sistema(Tce))
        {
            await using var ambito = sistema.CreateAsyncScope();
            var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            await DenegarIndiceAsync(() => LeerParaIndiceAsync(db, contrato), "42501", SinContextoDeSistema);
        }
        await using (var sinFirma = await AbrirRuntimeAsync())
        {
            await EjecutarEnAsync(sinFirma, $"SELECT set_config('app.tenant_id', '{Tce.Id}', false)");
            await DenegarIndiceAsync(() => LeerEnAsync(sinFirma, contrato), "42501", SinContextoDeSistema);
        }

        await using var tec = Runtime(Tec);
        (await tec.AccesosLecturaInbound.AnyAsync()).Should().BeFalse();
        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle("control: el mismo contrato sí se lee como Sistema");
    }

    [Fact]
    public async Task Una_sesion_de_persona_no_se_hace_pasar_por_Sistema_con_SET()
    {
        await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();
        await ConcederIndiceAsync();
        await using var persona = await AbrirRuntimeAsync();
        var suyo = await ContextoRlsDePruebas.FirmarAsync(persona, Tce.Id, Tce.Id, Tce.Usuario);

        // Las variables sueltas no cuentan: manda la carga firmada.
        await FijarContextoAsync(persona, suyo);
        await EjecutarEnAsync(persona, "SET app.usuario_id = ''");
        await DenegarIndiceAsync(() => LeerEnAsync(persona, contrato), "42501", SinContextoDeSistema);

        // Reescribir la carga propia rompe la firma, también si solo cambia el origen.
        var soloOrigen = suyo.Replace("|peticion|", "|ambito|", StringComparison.Ordinal);
        soloOrigen.Should().NotBe(suyo);
        foreach (var falso in new[] { soloOrigen, soloOrigen.Replace(Tce.Usuario.ToString(), "", StringComparison.Ordinal) })
        {
            await FijarContextoAsync(persona, falso);
            await DenegarIndiceAsync(() => LeerEnAsync(persona, contrato), "42501", "contexto RLS con firma inválida");
        }

        // Un contexto de Sistema auténtico solo vale en la conexión para la que se firmó.
        await using var sistema = await AbrirRuntimeAsync();
        sistema.ProcessID.Should().NotBe(persona.ProcessID);
        var deSistema = await ContextoRlsDePruebas.FirmarAsync(sistema, Tce.Id);
        await FijarContextoAsync(persona, deSistema);
        await DenegarIndiceAsync(() => LeerEnAsync(persona, contrato), "42501", "contexto RLS firmado para otra conexión");

        await FijarContextoAsync(sistema, deSistema);
        (await LeerEnAsync(sistema, contrato)).Should().Be(1, "control: ese mismo contexto sí lee en su conexión");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_conexion_del_pool_que_uso_Sistema_no_deja_su_contexto_a_la_siguiente_sesion(bool enTransaccion)
    {
        await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();
        await ConcederIndiceAsync();
        var cadena = new NpgsqlConnectionStringBuilder(BaseDatosPostgresDePruebas.CadenaComoRuntime(Cadena))
        {
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 1,
            ApplicationName = $"pool-indice-{Guid.NewGuid():N}",
        }.ConnectionString;
        await using var origen = NpgsqlDataSource.Create(cadena);
        int proceso;
        await using (var sistema = await origen.OpenConnectionAsync())
        {
            proceso = sistema.ProcessID;
            var token = await ContextoRlsDePruebas.FirmarAsync(sistema, Tce.Id);
            if (enTransaccion)
            {
                await using var transaccion = await sistema.BeginTransactionAsync();
                await FijarContextoAsync(sistema, token, local: true);
                (await LeerEnAsync(sistema, contrato)).Should().Be(1);
                await transaccion.CommitAsync();
                // Lo fijado para la transacción acaba con ella, sin esperar a devolver la conexión.
                await DenegarIndiceAsync(() => LeerEnAsync(sistema, contrato), "42501", SinContextoDeSistema);
            }
            else
            {
                await FijarContextoAsync(sistema, token);
                (await LeerEnAsync(sistema, contrato)).Should().Be(1);
            }
        }

        await using var persona = await origen.OpenConnectionAsync();
        persona.ProcessID.Should().Be(proceso, "control: es la misma conexión física");
        await DenegarIndiceAsync(() => LeerEnAsync(persona, contrato), "42501", SinContextoDeSistema);
        await ContextoRlsDePruebas.FijarAsync(persona, Tce.Id, Tce.Id, Tce.Usuario);
        await DenegarIndiceAsync(() => LeerEnAsync(persona, contrato), "42501", SinContextoDeSistema);
    }

    [Fact]
    public async Task El_contrato_de_otro_Tenant_no_entrega_nada_ni_deja_traza()
    {
        await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();

        (await LeerComoSistemaAsync(OtroTce, contrato)).Should().BeEmpty();
        (await LeerComoSistemaAsync(Tec, contrato)).Should().BeEmpty("el Tenant TEC del contrato tampoco es su Tenant lector");
        (await LeerComoSistemaAsync(Tce, Guid.NewGuid())).Should().BeEmpty();

        await using var tec = Runtime(Tec);
        (await tec.AccesosLecturaInbound.AnyAsync()).Should().BeFalse();
        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle("control");
    }

    [Fact]
    public async Task Sin_lectura_vigente_no_hay_filas_y_con_lectura_sin_Documentos_hay_una_vacia()
    {
        await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var contrato = await ContratoDeTceAsync();
        await using var tec = Runtime(Tec);

        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle().Which.DocumentoId.Should().BeNull();
        (await tec.AccesosLecturaInbound.CountAsync()).Should().Be(1, "la lectura concedida se registra también vacía");

        tec.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(Tce.Id, Tec.Usuario, DateTime.UtcNow));
        await tec.SaveChangesAsync();
        (await LeerComoSistemaAsync(Tce, contrato)).Should().BeEmpty();
        (await tec.AccesosLecturaInbound.CountAsync()).Should().Be(1, "sin lectura no hay traza");
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_no_se_lee_para_el_indice_y_al_restaurarlo_vuelve()
    {
        await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();
        await using var tec = Runtime(Tec);
        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle().Which.DocumentoId.Should().NotBeNull("control");

        await MarcarBajaDelCentroAsync(true);
        (await LeerComoSistemaAsync(Tce, contrato)).Should().BeEmpty("sin fila: no hay lectura, que no es lo mismo que no haber Documentos");
        (await tec.AccesosLecturaInbound.CountAsync()).Should().Be(1, "sin lectura no hay traza");

        await MarcarBajaDelCentroAsync(false);
        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle().Which.DocumentoId.Should().NotBeNull();

        async Task MarcarBajaDelCentroAsync(bool deBaja)
        {
            await using var tce = Runtime(Tce);
            var centro = await tce.ContratosAcceso.Where(c => c.Id == contrato).Select(c => c.CentroId).SingleAsync();
            (await tce.Centros.IgnoreQueryFilters().Where(c => c.TenantId == Tce.Id && c.Id == centro)
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.EstaEliminado, deBaja)
                    .SetProperty(x => x.EliminadoEnUtc, deBaja ? DateTime.UtcNow : (DateTime?)null))).Should().Be(1);
        }
    }

    /// <summary>
    /// La lectura pasa la primera comprobación y espera; mientras tanto, otra sesión confirma el cambio. Decide la sentencia que
    /// entrega y traza, que lo vuelve a mirar.
    /// </summary>
    [Theory]
    [InlineData("nada", 1)]
    [InlineData("baja del Centro", 0)]
    [InlineData("revocación", 0)]
    public async Task Un_cambio_confirmado_a_mitad_de_la_lectura_del_indice_se_tiene_en_cuenta(string cambio, int esperado)
    {
        await SubirConSenalAsync(perder: false);
        var contrato = await ContratoDeTceAsync();
        await ConcederIndiceAsync();
        await using var sistema = await AbrirRuntimeAsync();
        await FijarContextoAsync(sistema, await ContextoRlsDePruebas.FirmarAsync(sistema, Tce.Id));

        await using var otra = new NpgsqlConnection(Cadena);
        await otra.OpenAsync();
        await using var transaccion = await otra.BeginTransactionAsync();
        // Las comprobaciones no tocan esta tabla: solo se detiene la sentencia que entrega, porque inserta la traza.
        await EjecutarEnAsync(otra, """LOCK TABLE public."AccesosLecturaInbound" IN SHARE MODE""");
        var lectura = LeerEnAsync(sistema, contrato);
        await EsperarCandadoAsync(sistema.ProcessID);
        if (cambio == "baja del Centro")
            await EjecutarEnAsync(otra, $"""UPDATE public."Centros" SET "EstaEliminado" = true WHERE "TenantId" = '{Tce.Id}'""");
        else if (cambio == "revocación")
            await EjecutarEnAsync(otra, $"""
                INSERT INTO public."RevocacionesLecturaTenantTce" ("Id", "TenantId", "TenantTceId", "RevocadaPorUsuarioId", "RevocadaEnUtc")
                VALUES (gen_random_uuid(), '{Tec.Id}', '{Tce.Id}', '{Tec.Usuario}', now())
                """);
        await transaccion.CommitAsync();

        (await lectura).Should().Be(esperado);
        await using var tec = Runtime(Tec);
        (await tec.AccesosLecturaInbound.CountAsync()).Should().Be(esperado, "sin lectura no hay traza");

        async Task EsperarCandadoAsync(int proceso)
        {
            await using var mira = new NpgsqlConnection(Cadena);
            await mira.OpenAsync();
            await using var orden = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_locks WHERE pid = @pid AND NOT granted)", mira);
            orden.Parameters.AddWithValue("pid", proceso);
            for (var intento = 0; !(bool)(await orden.ExecuteScalarAsync())!; intento++)
            {
                lectura.IsCompleted.Should().BeFalse("la lectura tiene que esperar el candado");
                intento.Should().BeLessThan(400, "la lectura no llegó a esperar el candado");
                await Task.Delay(25);
            }
        }
    }

    [Fact]
    public async Task El_certificado_de_aptitud_no_entra_en_la_lectura_del_indice()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana", salud: true);
        await using (var proveedor = Aplicacion(Tec))
        {
            using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
            await using var ambito = proveedor.CreateAsyncScope();
            (await SubirAsync(ambito.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }

        (await LeerComoSistemaAsync(Tce, fila.ContratoAccesoId)).Should().ContainSingle().Which.DocumentoId.Should().BeNull();

        await using var persona = Runtime(Tce);
        (await persona.Database.SqlQuery<Guid>($"""
            SELECT "DocumentoId" AS "Value" FROM public.app_inbound_documentos_autorizados_v2({fila.ContratoAccesoId})
            """).ToListAsync()).Should().ContainSingle("control: quien valida sí lo lee por su vía");
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task La_lectura_del_indice_exige_READ_COMMITTED(IsolationLevel aislamiento)
    {
        await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var contrato = await ContratoDeTceAsync();
        await ConcederIndiceAsync();
        using var tenant = AmbitoTenantExplicito.Establecer(Tce.Id);
        await using var sistema = Sistema(Tce);
        await using var ambito = sistema.CreateAsyncScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        // Con reintentos configurados, la transacción propia va dentro de la estrategia de ejecución.
        await DenegarIndiceAsync(() => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaccion = await db.Database.BeginTransactionAsync(aislamiento);
            await LeerParaIndiceAsync(db, contrato);
        }), "25000", "READ COMMITTED");
    }

    [Fact]
    public async Task La_base_no_admite_una_persona_como_Sistema_ni_una_lectura_humana_sin_usuario()
    {
        await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var contrato = await ContratoDeTceAsync();
        (await LeerComoSistemaAsync(Tce, contrato)).Should().ContainSingle();

        await using var conexion = new NpgsqlConnection(Cadena);
        await conexion.OpenAsync();
        foreach (var cambio in new[] { "\"UsuarioId\" = gen_random_uuid()", "\"Tipo\" = 'Listado'" })
        {
            await using var orden = new NpgsqlCommand($"""UPDATE public."AccesosLecturaInbound" SET {cambio}""", conexion);
            Func<Task> alterar = () => orden.ExecuteNonQueryAsync();
            var fallo = (await alterar.Should().ThrowAsync<PostgresException>()).Which;
            (fallo.SqlState, fallo.ConstraintName).Should().Be(("23514", "CK_AccesosLecturaInbound_UsuarioSegunTipo"));
        }

        await using var persona = Runtime(Tec);
        Func<Task> fabricar = () => persona.Database.ExecuteSqlAsync($"""
            INSERT INTO public."AccesosLecturaInbound" SELECT * FROM public."AccesosLecturaInbound"
            """);
        (await fabricar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501", "el runtime no escribe trazas");
    }

    private async Task<Guid> ContratoDeTceAsync()
    {
        await using var tce = Runtime(Tce);
        return await tce.ContratosAcceso.Select(c => c.Id).SingleAsync();
    }

    private async Task<List<FilaParaIndice>> LeerComoSistemaAsync(Sesion lector, Guid contrato, bool conceder = true)
    {
        if (conceder)
            await ConcederIndiceAsync();
        using var tenant = AmbitoTenantExplicito.Establecer(lector.Id);
        await using var sistema = Sistema(lector);
        await using var ambito = sistema.CreateAsyncScope();
        return await LeerParaIndiceAsync(ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), contrato);
    }

    private static Task<List<FilaParaIndice>> LeerParaIndiceAsync(CaeManagerDbContext contexto, Guid contrato) =>
        contexto.Database.SqlQuery<FilaParaIndice>($"SELECT * FROM public.app_inbound_documentos_para_indice({contrato})").ToListAsync();

    // «42501» también es un permiso denegado: el mensaje dice qué guarda ha respondido.
    private static async Task DenegarIndiceAsync(Func<Task> lectura, string estadoSql, string mensaje)
    {
        var fallo = (await lectura.Should().ThrowAsync<PostgresException>()).Which;
        fallo.SqlState.Should().Be(estadoSql);
        fallo.MessageText.Should().Contain(mensaje);
    }

    private Task ConcederIndiceAsync() => FuncionesInboundSinConsumidorDePrueba.ConcederAlRuntimeAsync(Cadena, FirmaDelIndice);

    private async Task<NpgsqlConnection> AbrirRuntimeAsync()
    {
        var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(Cadena));
        await conexion.OpenAsync();
        return conexion;
    }

    private static async Task EjecutarEnAsync(NpgsqlConnection conexion, string sql)
    {
        await using var orden = new NpgsqlCommand(sql, conexion);
        await orden.ExecuteNonQueryAsync();
    }

    private static async Task FijarContextoAsync(NpgsqlConnection conexion, string token, bool local = false)
    {
        await using var orden = new NpgsqlCommand("SELECT set_config('app.contexto', @token, @local)", conexion);
        orden.Parameters.AddWithValue("token", token);
        orden.Parameters.AddWithValue("local", local);
        await orden.ExecuteNonQueryAsync();
    }

    // Cuántos Documentos entrega, llamada por SQL en una conexión del runtime.
    private static async Task<int> LeerEnAsync(NpgsqlConnection conexion, Guid contrato)
    {
        await using var orden = new NpgsqlCommand(
            "SELECT count(\"DocumentoId\")::int FROM public.app_inbound_documentos_para_indice(@contrato)", conexion);
        orden.Parameters.AddWithValue("contrato", contrato);
        return (int)(await orden.ExecuteScalarAsync())!;
    }

    private sealed class FilaParaIndice
    {
        public Guid? DocumentoId { get; init; }
        public Guid? TrabajadorId { get; init; }
        public string? TipoDocumentoNombre { get; init; }
        public DateTime? SubidoUtc { get; init; }
    }
}
