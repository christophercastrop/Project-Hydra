using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// Vínculo del contrato de acceso con el Tenant TEC por el CIF de su Empresa contratista (DN-1 (b), decisión de Chris del
/// 2026-12-05): <c>app_inbound_vincular_contrato_por_cif(p_contrato, p_version)</c> bajo <c>cae_app_runtime</c> con el contexto
/// firmado. Resuelve el CIF de la Empresa contratista del propio contrato en <c>CifsPropietarioTenant</c> (sembrada aquí con la
/// identidad propietaria: su escritor de Plataforma va en otra PR), escribe el vínculo una sola vez, el disparador lo copia a
/// las participaciones, deja la traza del cotejo y cuenta para sus límites; nunca devuelve el Tenant TEC, y un contrato de otro
/// Tenant es «sin coincidencia».
/// </summary>
public partial class VinculoContratoPorCifBajoRuntimeTests : IAsyncLifetime
{
    private const string CifTec = "B10380194";
    private const string CifSinTenant = "B10380251";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _otroTce = new("Otro Tenant TCE");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _tceSinLinea = new("Tenant TCE sin línea Inbound");
    private readonly Guid _gestora = Guid.NewGuid();
    private Guid _contrato;
    private Guid _contratoSinTenant;
    private Guid _contratoAjeno;
    private Guid _contratoSinLinea;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _otroTce, _tec, _tceSinLinea);
            await contexto.SaveChangesAsync();
        }

        _contrato = await ContratoAsync(_tce.Id, "B10380186", CifTec, conLineaInbound: true);
        _contratoSinTenant = await ContratoAsync(_tce.Id, "B10380202", CifSinTenant, conLineaInbound: false);
        // Un contrato de otro Tenant TCE con la misma Empresa contratista: el Tenant del contexto no puede vincularlo.
        _contratoAjeno = await ContratoAsync(_otroTce.Id, "B10380186", CifTec, conLineaInbound: true);
        // La misma Empresa contratista en un Tenant TCE sin la línea Inbound: el CIF coincidiría, pero la función lo niega.
        _contratoSinLinea = await ContratoAsync(_tceSinLinea.Id, "B10380186", CifTec, conLineaInbound: false);
        await using (var contexto = Contexto(_tec.Id))
        {
            contexto.Empresas.Add(new Empresa("Montajes Moncayo S.L.", CifTec));
            await contexto.SaveChangesAsync();
        }

        await EjecutarComoPropietarioAsync($"""
            INSERT INTO "CifsPropietarioTenant" ("TenantId", "Cif") VALUES ('{_tec.Id}', '{CifTec}');
            UPDATE "Tenants" SET "EsParticipanteTec" = true WHERE "Id" = '{_tec.Id}';
            """);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    /// <summary>
    /// Quien vincula no puede saber si la Empresa contratista no tiene cuenta o si la tiene y le falta acreditar su CIF: las dos cosas
    /// son dato de otro Tenant. La pantalla pinta lo que responde la función, así que la igualdad se comprueba aquí.
    /// </summary>
    [Fact]
    public async Task Sin_cuenta_y_con_el_CIF_sin_acreditar_responden_exactamente_lo_mismo()
    {
        var sinCuenta = await VincularComoRuntimeAsync(_tce.Id, _contratoSinTenant, await VersionAsync(_contratoSinTenant));
        await EjecutarComoPropietarioAsync($"""DELETE FROM "CifsPropietarioTenant" WHERE "TenantId" = '{_tec.Id}';""");

        var sinAcreditar = await VincularComoRuntimeAsync(_tce.Id, _contrato, await VersionAsync(_contrato));

        sinCuenta.Valor.Should().Be("SinCoincidencia");
        sinAcreditar.Valor.Should().Be(sinCuenta.Valor);
        sinAcreditar.Columnas.Should().Equal(sinCuenta.Columnas);
        (await EscalarAsync($"""
            SELECT string_agg("Cif" || ':' || "Encontrado"::text, ',' ORDER BY "Cif")
              FROM "ConsultasCifInbound" WHERE "TenantConsultanteId" = '{_tce.Id}' AND "Papel" = 'Consultante'
            """)).Should().Be($"{CifTec}:false,{CifSinTenant}:false", "los dos casos gastan un cotejo del límite y ninguno lo encuentra");
    }

    [Fact]
    public async Task Resuelve_el_CIF_escribe_el_vinculo_lo_copia_a_las_participaciones_y_deja_la_traza_sin_devolver_el_Tenant_TEC()
    {
        var version = await VersionAsync(_contrato);

        var (columnas, valor) = await VincularComoRuntimeAsync(_tce.Id, _contrato, version);

        columnas.Should().ContainSingle();
        valor.Should().Be("Vinculado").And.NotContain(_tec.Id.ToString());
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().Be(_tec.Id.ToString());
        (await EscalarAsync($"""SELECT "Version"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().NotBe(version.ToString());
        (await EscalarAsync($"""
            SELECT count(*)::text FROM "ParticipacionesContratoAcceso"
             WHERE "ContratoAccesoId" = '{_contrato}' AND "TenantContratistaId" = '{_tec.Id}'
            """)).Should().Be("1", "TR_ContratosAcceso_CopiaTenantContratista copia el vínculo a la participación de la Empresa contratista");
        (await EscalarAsync($"""
            SELECT string_agg("Papel" || ':' || ("TenantId" = '{_tce.Id}')::text || ':' || "Encontrado"::text, ',' ORDER BY "Papel")
              FROM "ConsultasCifInbound" WHERE "TenantConsultanteId" = '{_tce.Id}' AND "Cif" = '{CifTec}'
            """)).Should().Be("Consultado:false:true,Consultante:true:true");

        var segunda = await VincularComoRuntimeAsync(_tce.Id, _contrato, await VersionAsync(_contrato));
        segunda.Valor.Should().Be("YaVinculado");
        (await ContarTrazaAsync(_tce.Id)).Should().Be(1, "un contrato ya vinculado no coteja ni cuenta");
        (await EscalarAsync($"""
            SELECT count(*)::text FROM "EventosBandejaSalida"
             WHERE "TenantId" = '{_tce.Id}' AND "AgregadoId" = '{_contrato}' AND "Tipo" = 'Inbound.RecalcularCumplimiento'
            """)).Should().Be("1", "repetir el vínculo por CIF no publica otro recálculo");
    }

    [Fact]
    public async Task Un_contrato_de_otro_Tenant_es_sin_coincidencia_y_no_se_toca()
    {
        var (_, valor) = await VincularComoRuntimeAsync(_tce.Id, _contratoAjeno, await VersionAsync(_contratoAjeno));

        valor.Should().Be("SinCoincidencia");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contratoAjeno}'""")).Should().BeNull();
        (await ContarTrazaAsync(_tce.Id)).Should().Be(0);

        // Control positivo: el mismo contrato, desde su propio Tenant TCE (con la línea Inbound), sí se vincula.
        (await VincularComoRuntimeAsync(_otroTce.Id, _contratoAjeno, await VersionAsync(_contratoAjeno))).Valor.Should().Be("Vinculado");
    }

    /// <summary>
    /// R3-02 con un cierre concurrente del contrato DESTINO (ronda 1 de Codex). El vínculo lee el contrato con
    /// <c>FOR UPDATE</c> y comprueba que está abierto antes de tomar los candados del cotejo. Con el candado del usuario
    /// retenido por otra transacción, el vínculo queda parado justo después de esa lectura, y un cierre del mismo contrato
    /// tiene que esperar a la fila: con <c>lock_timeout</c> recibe 55P03. Sin <c>FOR UPDATE</c> el cierre pasaría, y el
    /// vínculo ya habría dado el contrato por abierto. Al soltar el candado, el vínculo termina y el contrato queda abierto.
    /// </summary>
    [Fact]
    public async Task El_vinculo_bloquea_el_contrato_destino_antes_del_cotejo_y_un_cierre_concurrente_espera()
    {
        var version = await VersionAsync(_contrato);
        await using var candado = new NpgsqlConnection(_cadena);
        await candado.OpenAsync();
        await using var retencion = await candado.BeginTransactionAsync();
        await using (var tomar = new NpgsqlCommand(
                         "SELECT pg_advisory_xact_lock(hashtextextended('app_inbound_empresa_por_cif:usuario:' || @usuario::text, 0));",
                         candado, retencion))
        {
            tomar.Parameters.AddWithValue("usuario", _gestora);
            await tomar.ExecuteNonQueryAsync();
        }

        var vinculo = VincularComoRuntimeAsync(_tce.Id, _contrato, version);
        await EsperarABloqueoAsync("advisory", vinculo);

        await using (var cierre = new NpgsqlConnection(_cadena))
        {
            await cierre.OpenAsync();
            await using var cerrar = new NpgsqlCommand(
                """SET lock_timeout = '1s'; UPDATE public."ContratosAcceso" SET "Estado" = 'Finalizado', "FechaCierreReal" = @hoy WHERE "Id" = @id""",
                cierre);
            cerrar.Parameters.AddWithValue("id", _contrato);
            cerrar.Parameters.AddWithValue("hoy", DiaDeNegocio.Hoy());
            var ejecutar = () => cerrar.ExecuteNonQueryAsync();
            (await ejecutar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable,
                "el vínculo retiene la fila del contrato desde su lectura (FOR UPDATE)");
        }

        await retencion.CommitAsync();
        (await vinculo).Valor.Should().Be("Vinculado");
        (await EscalarAsync($"""SELECT "Estado" || '/' || coalesce("FechaCierreReal"::text, '-') FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'"""))
            .Should().Be("Activo/-", "el cierre que esperaba no se aplicó");
    }

    /// <summary>
    /// El caso inverso: el cierre del contrato DESTINO está en curso cuando llega el vínculo, que espera a la fila en su
    /// <c>FOR UPDATE</c>. Al confirmarse el cierre, el vínculo relee la fila cerrada y responde <c>SinCoincidencia</c>, sin
    /// vincular ni dejar traza. El cierre no renueva la Version, para que lo decida la comprobación de contrato abierto y no
    /// la de la Version. Sin <c>FOR UPDATE</c> el vínculo leería el contrato abierto, cotejaría y acabaría en el error del
    /// disparador <c>TR_ContratosAcceso_VinculoSoloAbierto</c>, no en <c>SinCoincidencia</c>.
    /// </summary>
    [Fact]
    public async Task Con_el_cierre_del_destino_confirmado_mientras_esperaba_el_vinculo_no_vincula()
    {
        var version = await VersionAsync(_contrato);
        await using var cierre = new NpgsqlConnection(_cadena);
        await cierre.OpenAsync();
        await using var transaccion = await cierre.BeginTransactionAsync();
        await using (var cerrar = new NpgsqlCommand(
                         """UPDATE public."ContratosAcceso" SET "Estado" = 'Finalizado', "FechaCierreReal" = @hoy WHERE "Id" = @id""",
                         cierre, transaccion))
        {
            cerrar.Parameters.AddWithValue("id", _contrato);
            cerrar.Parameters.AddWithValue("hoy", DiaDeNegocio.Hoy());
            (await cerrar.ExecuteNonQueryAsync()).Should().Be(1);
        }

        var vinculo = VincularComoRuntimeAsync(_tce.Id, _contrato, version);
        await EsperarABloqueoAsync("transactionid", vinculo);
        await transaccion.CommitAsync();

        (await vinculo).Valor.Should().Be("SinCoincidencia");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
        (await ContarTrazaAsync(_tce.Id)).Should().Be(0, "el contrato cerrado no coteja ni cuenta para los límites");
    }

    /// <summary>
    /// Espera, sondeando el catálogo, a que una conexión de esta base esté esperando un bloqueo del tipo dado. Si la tarea
    /// termina antes, no esperaba a nadie, y el test falla.
    /// </summary>
    private async Task EsperarABloqueoAsync(string tipo, Task esperando)
    {
        await using var observadora = new NpgsqlConnection(_cadena);
        await observadora.OpenAsync();
        var limite = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (esperando.IsCompleted)
            {
                await esperando;
                throw new InvalidOperationException($"Terminó sin esperar un bloqueo {tipo}: nada lo retenía.");
            }
            await using (var espera = new NpgsqlCommand(
                             // De esta base solamente: el clúster de pruebas es compartido y pg_locks no da la base de un transactionid.
                             "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND wait_event = @tipo",
                             observadora))
            {
                espera.Parameters.AddWithValue("tipo", tipo);
                if ((long)(await espera.ExecuteScalarAsync())! >= 1)
                    return;
            }
            DateTime.UtcNow.Should().BeBefore(limite, $"la conexión no llegó a esperar un bloqueo {tipo}");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Sin_coincidencia_cuenta_y_deja_traza_y_otra_Version_no_escribe()
    {
        (await VincularComoRuntimeAsync(_tce.Id, _contratoSinTenant, await VersionAsync(_contratoSinTenant))).Valor.Should().Be("SinCoincidencia");
        (await ContarTrazaAsync(_tce.Id)).Should().Be(1, "un vínculo sin coincidencia también cuenta: es el que serviría para enumerar CIF");

        (await VincularComoRuntimeAsync(_tce.Id, _contrato, Guid.NewGuid())).Valor.Should().Be("ConflictoVersion");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
    }

    /// <summary>
    /// R3-02 (Chris, 2026-12-10) bajo <c>cae_app_runtime</c>: un contrato Cancelado o Finalizado del propio Tenant TCE, con la
    /// Version correcta y una Empresa contratista cuyo CIF sí es de un Tenant TEC elegible, no se vincula: «sin coincidencia»
    /// sin cotejar, sin contar para los límites y sin escribir. Control: el contrato abierto con el mismo CIF sí se vincula.
    /// </summary>
    [Theory]
    [InlineData("Finalizado", "Finalizado")]
    [InlineData("Cancelado", "Cancelado")]
    // Solo lo decide el cierre real: la columna se queda en Suspendido y su estado efectivo es Finalizado.
    [InlineData("SuspendidoFinalizado", "Suspendido")]
    public async Task Un_contrato_cerrado_no_se_vincula_por_CIF_ni_gasta_cotejo(string caso, string columnaEstado)
    {
        // Un Tenant TCE propio, con la línea Inbound: el CIF de la Empresa contratista es único por Tenant, y _tce ya lo usa.
        var tceCerrado = new Tenant($"Tenant TCE con un contrato {caso}");
        await using (var contexto = Contexto(_tce.Id))
        {
            contexto.Tenants.Add(tceCerrado);
            await contexto.SaveChangesAsync();
        }
        var hoy = DiaDeNegocio.Hoy();
        var cerrado = caso switch
        {
            "Finalizado" => await ContratoAsync(tceCerrado.Id, "B10380186", CifTec, conLineaInbound: true, cerrar: c => c.Finalizar(hoy, hoy)),
            "Cancelado" => await ContratoAsync(tceCerrado.Id, "B10380186", CifTec, conLineaInbound: true, diasHastaElInicio: 10,
                cerrar: c => c.Cancelar(hoy, tieneActividad: false)),
            _ => await ContratoAsync(tceCerrado.Id, "B10380186", CifTec, conLineaInbound: true, cerrar: c =>
            {
                c.Suspender();
                c.Finalizar(hoy, hoy);
            }),
        };
        // Control de la siembra: el estado guardado y que la Empresa contratista del contrato tiene el CIF del Tenant TEC
        // elegible, así que sin la regla el contrato se vincularía.
        (await EscalarAsync($"""SELECT "Estado"::text FROM "ContratosAcceso" WHERE "Id" = '{cerrado}'""")).Should().Be(columnaEstado);
        (await EscalarAsync($"""
            SELECT e."Cif"::text FROM "ContratosAcceso" c JOIN "Empresas" e ON e."Id" = c."EmpresaContratistaId" AND e."TenantId" = c."TenantId"
             WHERE c."Id" = '{cerrado}' AND NOT e."EstaEliminado"
            """)).Should().Be(CifTec);

        (await VincularComoRuntimeAsync(tceCerrado.Id, cerrado, await VersionAsync(cerrado))).Valor.Should().Be("SinCoincidencia");

        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{cerrado}'""")).Should().BeNull();
        (await ContarTrazaAsync(tceCerrado.Id)).Should().Be(0, "un contrato cerrado no coteja ni cuenta para los límites");

        (await VincularComoRuntimeAsync(_tce.Id, _contrato, await VersionAsync(_contrato))).Valor.Should().Be("Vinculado",
            "control positivo: el contrato abierto con la misma Empresa contratista sí se vincula");
    }

    [Fact]
    public async Task El_vinculo_tampoco_cuenta_los_cotejos_vencidos_para_el_Usuario_ni_para_el_Tenant_TCE()
    {
        await EjecutarComoPropietarioAsync($"""
            INSERT INTO public."ConsultasCifInbound"
                   ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
            SELECT gen_random_uuid(), '{_tce.Id}', '{_tce.Id}', '{_gestora}', '{CifSinTenant}', 'Consultante', false,
                   now() - interval '12 months 1 second'
              FROM generate_series(1, {AnadeCotejoCifInbound.LimiteCotejosPorTenantDia});
            """);

        (await VincularComoRuntimeAsync(_tce.Id, _contrato, await VersionAsync(_contrato))).Valor.Should().Be("Vinculado");
    }

    private Task AgotarLimiteDeCotejosPorUsuarioAsync() =>
        EjecutarComoPropietarioAsync($"""
            INSERT INTO public."ConsultasCifInbound"
                   ("Id", "TenantId", "TenantConsultanteId", "UsuarioConsultanteId", "Cif", "Papel", "Encontrado", "OcurridoEnUtc")
            SELECT gen_random_uuid(), '{_tce.Id}', '{_tce.Id}', '{_gestora}', '{CifSinTenant}', 'Consultante', false, now()
              FROM generate_series(1, {AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora});
            """);

    [Fact]
    public async Task Los_limites_del_cotejo_cuentan_tambien_para_el_vinculo()
    {
        await AgotarLimiteDeCotejosPorUsuarioAsync();
        var version = await VersionAsync(_contrato);
        var llamada = () => VincularComoRuntimeAsync(_tce.Id, _contrato, version);

        (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("54000");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
        (await ContarTrazaAsync(_tce.Id)).Should().Be(AnadeCotejoCifInbound.LimiteCotejosPorUsuarioHora, "un vínculo rechazado no deja fila");
    }

    [Fact]
    public async Task Sin_contexto_firmado_recibe_42501_y_no_deja_traza()
    {
        var llamada = () => VincularComoRuntimeAsync(null, _contrato, Guid.NewGuid());

        (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
        (await EscalarAsync("""SELECT count(*)::text FROM "ConsultasCifInbound" """)).Should().Be("0");
    }

    [Fact]
    public async Task Un_Tenant_TCE_sin_linea_Inbound_vigente_recibe_42501_y_no_deja_traza()
    {
        var llamada = () => VincularComoRuntimeAsync(_tceSinLinea.Id, _contratoSinLinea, Guid.NewGuid());

        (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contratoSinLinea}'""")).Should().BeNull();
        (await ContarTrazaAsync(_tceSinLinea.Id)).Should().Be(0);
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task Fuera_de_READ_COMMITTED_recibe_25000_y_no_deja_traza(System.Data.IsolationLevel aislamiento)
    {
        var version = await VersionAsync(_contrato);
        var llamada = () => VincularComoRuntimeAsync(_tce.Id, _contrato, version, aislamiento);

        (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25000");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
        (await ContarTrazaAsync(_tce.Id)).Should().Be(0);
    }

    /// <summary>
    /// Un predicado de elegibilidad por caso: con cualquiera de ellos roto, el CIF del Tenant TEC deja de coincidir. Cuenta
    /// y deja traza como «no encontrado», igual que un CIF sin Tenant, y no vincula.
    /// </summary>
    [Theory]
    [InlineData("no participante")]
    [InlineData("no activo")]
    [InlineData("suspendido")]
    [InlineData("de plataforma")]
    [InlineData("sin Empresa propia")]
    [InlineData("dos Empresas propias")]
    public async Task Un_Tenant_TEC_no_elegible_es_sin_coincidencia_cuenta_y_no_vincula(string caso)
    {
        await RomperElegibilidadAsync(caso);

        (await VincularComoRuntimeAsync(_tce.Id, _contrato, await VersionAsync(_contrato))).Valor.Should().Be("SinCoincidencia", caso);
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{_contrato}'""")).Should().BeNull();
        (await EscalarAsync($"""
            SELECT string_agg("Papel" || ':' || "Encontrado"::text, ',') FROM "ConsultasCifInbound" WHERE "Cif" = '{CifTec}'
            """)).Should().Be("Consultante:false", "cuenta para los límites y no deja traza en el Tenant TEC");
    }

    [Fact]
    public async Task Control_positivo_de_la_teoria_sin_romper_nada_el_mismo_contrato_se_vincula()
    {
        (await VincularComoRuntimeAsync(_tce.Id, _contrato, await VersionAsync(_contrato))).Valor.Should().Be("Vinculado");
    }

    [Theory]
    [InlineData("12345678Z")]
    [InlineData("X1234567L")]
    public async Task Un_DNI_o_NIE_gasta_limite_y_es_sin_coincidencia_aunque_haya_un_Tenant_TEC_elegible_con_el(string nif)
    {
        // Un Tenant TEC participante, activo y con una sola Empresa propia, con ese NIF de Tenant propietario: solo la regla
        // de persona física (decisión de Chris del 2026-12-02) lo excluye.
        var autonomo = new Tenant("Tenant TEC de un autónomo");
        await using (var contexto = Contexto(_tce.Id))
        {
            contexto.Tenants.Add(autonomo);
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(autonomo.Id))
        {
            contexto.Empresas.Add(new Empresa("Autónomo de prueba", nif));
            await contexto.SaveChangesAsync();
        }
        await EjecutarComoPropietarioAsync($"""
            INSERT INTO "CifsPropietarioTenant" ("TenantId", "Cif") VALUES ('{autonomo.Id}', '{nif}');
            UPDATE "Tenants" SET "EsParticipanteTec" = true WHERE "Id" = '{autonomo.Id}';
            """);
        var contrato = await ContratoAsync(_tce.Id, "B10380210", nif, conLineaInbound: false);

        (await VincularComoRuntimeAsync(_tce.Id, contrato, await VersionAsync(contrato))).Valor.Should().Be("SinCoincidencia");
        (await EscalarAsync($"""SELECT "TenantContratistaId"::text FROM "ContratosAcceso" WHERE "Id" = '{contrato}'""")).Should().BeNull();
        (await EscalarAsync($"""
            SELECT string_agg("Papel" || ':' || "Encontrado"::text, ',') FROM "ConsultasCifInbound" WHERE "Cif" = '{nif}'
            """)).Should().Be("Consultante:false", "decisión n.º 5: toda búsqueda gasta límite, también la de un DNI o NIE");
    }

    [Fact]
    public async Task El_predicado_del_atajo_con_la_referencia_elegible_da_true_sin_devolver_el_Tenant_TEC_ni_dejar_traza()
    {
        await VincularComoPropietarioAsync(_contrato);

        var (columnas, valor) = await ElegibleComoRuntimeAsync(_tce.Id, _contrato);

        columnas.Should().ContainSingle();
        valor.Should().Be(true);
        (await EscalarAsync("""SELECT count(*)::text FROM "ConsultasCifInbound" """)).Should().Be("0",
            "maqueta de Vincular, n.º 3: el atajo no busca por CIF ni gasta límite");
    }

    [Theory]
    [InlineData("Finalizado", true, false)]
    [InlineData("Cancelado", false, false)]
    [InlineData("Rechazado", false, false)]
    [InlineData("Activo", true, false)]
    [InlineData("Suspendido", true, false)]
    [InlineData("Suspendido", false, true)]
    [InlineData("PendienteDeConfirmar", false, true)]
    [InlineData("PendienteDeConfirmar", true, true)]
    public async Task El_predicado_del_atajo_exige_una_referencia_sin_estado_final(string estado, bool conCierre, bool elegible)
    {
        await VincularComoPropietarioAsync(_contrato);
        (await ElegibleComoRuntimeAsync(_tce.Id, _contrato)).Valor.Should().Be(true, "control: la referencia activa es elegible");

        // El vínculo precede al cierre. La versión anterior podía escribir el cierre real sin cambiar el estado.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var cambiar = new NpgsqlCommand(
            """
            UPDATE public."ContratosAcceso"
               SET "Estado" = @estado, "FechaCierreReal" = CASE WHEN @conCierre THEN @hoy END
             WHERE "Id" = @id
            """, conexion);
        cambiar.Parameters.AddWithValue("estado", estado);
        cambiar.Parameters.AddWithValue("conCierre", conCierre);
        cambiar.Parameters.AddWithValue("hoy", DiaDeNegocio.Hoy());
        cambiar.Parameters.AddWithValue("id", _contrato);
        (await cambiar.ExecuteNonQueryAsync()).Should().Be(1);

        (await ElegibleComoRuntimeAsync(_tce.Id, _contrato)).Valor.Should().Be(elegible);
    }

    [Fact]
    public async Task El_predicado_del_atajo_con_el_Tenant_TEC_de_la_referencia_no_participante_da_false()
    {
        await VincularComoPropietarioAsync(_contrato);
        await RomperElegibilidadAsync("no participante");

        (await ElegibleComoRuntimeAsync(_tce.Id, _contrato)).Valor.Should().Be(false);
    }

    [Fact]
    public async Task El_predicado_del_atajo_con_una_referencia_de_otro_Tenant_TCE_da_false()
    {
        await VincularComoPropietarioAsync(_contratoAjeno);

        (await ElegibleComoRuntimeAsync(_tce.Id, _contratoAjeno)).Valor.Should().Be(false,
            "el contrato de referencia tiene que ser del Tenant del contexto: no dice nada del Tenant TEC de otro Tenant TCE");
        // Control positivo: la misma referencia, desde su propio Tenant TCE, es elegible.
        (await ElegibleComoRuntimeAsync(_otroTce.Id, _contratoAjeno)).Valor.Should().Be(true);
    }

    [Fact]
    public async Task El_predicado_del_atajo_sin_contexto_firmado_o_sin_linea_Inbound_recibe_42501()
    {
        await VincularComoPropietarioAsync(_contrato);
        await VincularComoPropietarioAsync(_contratoSinLinea);
        var sinContexto = () => ComoRuntimeAsync(
            "SELECT * FROM public.app_inbound_tenant_tec_elegible_para_contrato(@referencia);", null,
            System.Data.IsolationLevel.ReadCommitted, ("referencia", _contrato));
        var sinLinea = () => ElegibleComoRuntimeAsync(_tceSinLinea.Id, _contratoSinLinea);

        (await sinContexto.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
        (await sinLinea.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501",
            "la referencia es de su Tenant y está vinculada a un Tenant TEC elegible: solo la línea Inbound lo niega");
        // Control positivo: con contexto y línea, la misma comprobación responde.
        (await ElegibleComoRuntimeAsync(_tce.Id, _contrato)).Valor.Should().Be(true);
    }

    [Fact]
    public async Task El_predicado_del_atajo_con_una_referencia_sin_vincular_o_eliminada_da_false()
    {
        (await ElegibleComoRuntimeAsync(_tce.Id, _contrato)).Valor.Should().Be(false, "sin vincular no hay Tenant TEC que copiar");

        await VincularComoPropietarioAsync(_contrato);
        (await ElegibleComoRuntimeAsync(_tce.Id, _contrato)).Valor.Should().Be(true, "control: vinculada y elegible");

        await EjecutarComoPropietarioAsync($"""
            UPDATE "ContratosAcceso" SET "EstaEliminado" = true, "EliminadoEnUtc" = now(), "EliminadoPorUsuarioId" = '{_gestora}'
             WHERE "Id" = '{_contrato}'
            """);
        (await ElegibleComoRuntimeAsync(_tce.Id, _contrato)).Valor.Should().Be(false, "una referencia eliminada no cuenta");
    }

    /// <summary>
    /// Paridad entre la regla auxiliar del vínculo y del atajo (<c>app_inbound_tenant_tec_elegible</c>) y la copia del mismo
    /// criterio en el cotejo de CIF (<c>app_inbound_empresa_por_cif</c>, migración 20261202202323), que no la usa: para el
    /// mismo Tenant TEC, en cada estado, las dos vías dicen lo mismo, y lo que se espera. Si una de las dos copias cambia sola,
    /// esto se pone en rojo. No cubre el Tenant que pregunta ni el DNI o NIE, que el cotejo excluye fuera de la regla.
    /// </summary>
    [Theory]
    [InlineData("elegible", true)]
    [InlineData("no participante", false)]
    [InlineData("no activo", false)]
    [InlineData("suspendido", false)]
    [InlineData("de plataforma", false)]
    [InlineData("sin Empresa propia", false)]
    [InlineData("dos Empresas propias", false)]
    public async Task La_regla_auxiliar_y_el_cotejo_de_CIF_dan_lo_mismo_para_el_mismo_Tenant_TEC(string caso, bool elegible)
    {
        await RomperElegibilidadAsync(caso);

        var auxiliar = await EscalarAsync($"SELECT public.app_inbound_tenant_tec_elegible('{_tec.Id}', '{_tce.Id}')::text");
        var (_, filas) = await ComoRuntimeAsync(
            $"SELECT count(*) FROM public.app_inbound_empresa_por_cif('{CifTec}');", _tce.Id, System.Data.IsolationLevel.ReadCommitted);

        auxiliar.Should().Be(elegible ? "true" : "false", caso);
        ((long)filas! > 0).Should().Be(elegible, $"{caso}: el cotejo de CIF aplica el mismo criterio que la regla auxiliar");
    }

    private async Task RomperElegibilidadAsync(string caso)
    {
        if (caso == "elegible")
            return;

        if (caso == "dos Empresas propias")
        {
            await using var contexto = Contexto(_tec.Id);
            contexto.Empresas.Add(new Empresa("Hermana del grupo S.L.", "B10380269"));
            await contexto.SaveChangesAsync();
            return;
        }

        await EjecutarComoPropietarioAsync(caso switch
        {
            "no participante" => $"""UPDATE "Tenants" SET "EsParticipanteTec" = false WHERE "Id" = '{_tec.Id}'""",
            "no activo" => $"""UPDATE "Tenants" SET "Estado" = 'Suspendido' WHERE "Id" = '{_tec.Id}'""",
            "suspendido" => $"""UPDATE "Tenants" SET "EstadoComercial" = 'Suspendida' WHERE "Id" = '{_tec.Id}'""",
            "de plataforma" => $"""UPDATE "Tenants" SET "EsPlataforma" = true WHERE "Id" = '{_tec.Id}'""",
            "sin Empresa propia" => $"""UPDATE "Empresas" SET "EstaEliminado" = true WHERE "TenantId" = '{_tec.Id}'""",
            _ => throw new ArgumentOutOfRangeException(nameof(caso), caso, null),
        });
    }

    // El vínculo de la referencia del atajo, escrito con la identidad propietaria: lo que se mide es el predicado.
    private Task VincularComoPropietarioAsync(Guid contrato) =>
        EjecutarComoPropietarioAsync($"""UPDATE "ContratosAcceso" SET "TenantContratistaId" = '{_tec.Id}' WHERE "Id" = '{contrato}'""");

    private async Task<(List<string> Columnas, string? Valor)> VincularComoRuntimeAsync(
        Guid? tenant, Guid contrato, Guid version, System.Data.IsolationLevel aislamiento = System.Data.IsolationLevel.ReadCommitted)
    {
        var (columnas, valor) = await ComoRuntimeAsync(
            "SELECT * FROM public.app_inbound_vincular_contrato_por_cif(@contrato, @version);", tenant, aislamiento,
            ("contrato", contrato), ("version", version));
        return (columnas, (string?)valor);
    }

    private async Task<(List<string> Columnas, bool? Valor)> ElegibleComoRuntimeAsync(Guid tenant, Guid referencia)
    {
        var (columnas, valor) = await ComoRuntimeAsync(
            "SELECT * FROM public.app_inbound_tenant_tec_elegible_para_contrato(@referencia);", tenant,
            System.Data.IsolationLevel.ReadCommitted, ("referencia", referencia));
        return (columnas, (bool?)valor);
    }

    private async Task<(List<string> Columnas, object? Valor)> ComoRuntimeAsync(
        string sql, Guid? tenant, System.Data.IsolationLevel aislamiento, params (string Nombre, Guid Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync(aislamiento);
        if (tenant is { } conContexto)
            await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: conContexto, tenantOrigenId: conContexto, usuarioId: _gestora,
                local: true, transaccion: transaccion);

        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");

        var columnas = new List<string>();
        object? valor = null;
        await using (var comando = new NpgsqlCommand(sql, conexion, transaccion))
        {
            foreach (var (nombre, parametro) in parametros)
                comando.Parameters.AddWithValue(nombre, parametro);
            await using var lector = await comando.ExecuteReaderAsync();
            for (var i = 0; i < lector.FieldCount; i++)
                columnas.Add(lector.GetName(i));
            while (await lector.ReadAsync())
                valor = lector.IsDBNull(0) ? null : lector.GetValue(0);
        }

        await transaccion.CommitAsync();
        return (columnas, valor);
    }

    /// <param name="cerrar">Si tiene valor, cierra el contrato en dominio antes de guardarlo (R3-02).</param>
    private async Task<Guid> ContratoAsync(
        Guid tenant, string cifCliente, string cifContratista, bool conLineaInbound, int diasHastaElInicio = -10,
        Action<ContratoAcceso>? cerrar = null)
    {
        await using var contexto = Contexto(tenant);
        if (conLineaInbound)
            contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorDeltaSur",
                TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
        // Razón social única por llamada: la razón social de una Empresa no se repite en su Tenant (DatoEmpresaDuplicadoException),
        // y esta fixture crea varios contratos en el mismo Tenant TCE.
        var sufijo = Guid.NewGuid().ToString("N")[..8];
        var cliente = Empresa.CrearComoCliente($"Cliente empresarial titular {sufijo}", cifCliente, false, null, null);
        var contratista = Empresa.CrearComoContraparte($"Empresa contratista {sufijo}", cifContratista);
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del titular");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, DiaDeNegocio.Hoy().AddDays(diasHastaElInicio), null, null);
        cerrar?.Invoke(contrato);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        return contrato.Id;
    }

    private async Task<Guid> VersionAsync(Guid contrato) =>
        Guid.Parse((await EscalarAsync($"""SELECT "Version"::text FROM "ContratosAcceso" WHERE "Id" = '{contrato}'"""))!);

    private async Task<long> ContarTrazaAsync(Guid tenantConsultante) =>
        long.Parse((await EscalarAsync($"""
            SELECT count(*)::text FROM "ConsultasCifInbound" WHERE "TenantId" = '{tenantConsultante}' AND "Papel" = 'Consultante'
            """))!);

    private async Task<string?> EscalarAsync(string sql)
    {
        // Identidad propietaria: ve las filas de todos los Tenants sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        return await comando.ExecuteScalarAsync() as string;
    }

    private async Task EjecutarComoPropietarioAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    private CaeManagerDbContext Contexto(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
