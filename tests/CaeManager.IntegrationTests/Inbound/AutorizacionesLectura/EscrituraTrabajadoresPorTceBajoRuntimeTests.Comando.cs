using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.TrabajadoresContratistas;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Operaciones;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// La escritura con sus comandos completos, la transacción que reintenta como en producción y la Empresa contratista decidiendo a
/// la vez desde otra conexión; y lo que protege a las funciones: privilegios, límites de intentos y vuelta atrás.
/// </summary>
public partial class EscrituraTrabajadoresPorTceBajoRuntimeTests
{
    private static readonly TimeSpan Espera = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Las_dos_partes_asignan_a_la_vez_y_el_interbloqueo_se_repite_sin_duplicar_ni_perder_nada()
    {
        // El Cliente empresarial toma el candado del contrato y espera al contrato, retenido aquí. La Empresa contratista toma
        // entonces el Trabajador y espera al candado. Al soltar el contrato, cada una espera a la otra y PostgreSQL corta a una.
        var version = await VersionAsync(_ana);
        var centro = await EscalarAsync<Guid>("""SELECT "CentroId" FROM public."ContratosAcceso" WHERE "Id" = @b""", ("b", _b));
        var transacciones = new CuentaTransacciones();
        await using var control = Contexto(_tce.Id);
        await using var retencion = await control.Database.BeginTransactionAsync();
        await control.Database.ExecuteSqlAsync($"""SELECT 1 FROM public."ContratosAcceso" WHERE "Id" = {_b} FOR UPDATE""");

        await using var tce = Contexto(_tce.Id, _gestorTce, interceptor: transacciones);
        await tce.Database.OpenConnectionAsync();
        var correccion = Corregir(tce).Handle(
            new CorregirTrabajadorContratistaCommand(_a, _ana, version, "Ana", "Pérez", DniAna, "Gruista", [_b]), CancellationToken.None);
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, Pid(control), correccion, "la corrección espera al contrato con su candado tomado");

        await using var tec = Contexto(_tec.Id, _adminTec, interceptor: transacciones);
        var asignacion = Asignar(tec).Handle(new AsignarTrabajadorContratoAccesoCommand(_b, centro, _ana), CancellationToken.None);
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, Pid(tce), asignacion, "la asignación espera al candado con el Trabajador tomado");
        await retencion.CommitAsync();

        var delCliente = await correccion.WaitAsync(Espera);
        var deLaContratista = await asignacion.WaitAsync(Espera);

        transacciones.Iniciadas.Should().Be(3, "una de las dos se cortó y se repitió entera; con 2 no habría habido interbloqueo");
        delCliente.EsExitoso.Should().BeTrue(delCliente.Error.Mensaje);
        (await EscalarAsync<string>("""SELECT "Puesto" FROM public."Trabajadores" WHERE "Id" = @ana""", ("ana", _ana))).Should().Be("Gruista");
        (await RegistrosAsync(_tec.Id, RegistroAuditoria.AccionCorreccionPorCliente)).Should().ContainSingle();
        (await RegistrosAsync(_tce.Id, RegistroAuditoria.AccionCorreccionPorCliente)).Should().ContainSingle();
        var estado = await EscalarAsync<string>(
            """SELECT string_agg("Estado"::text, ',') FROM public."AsignacionesTrabajadorContratoAcceso" WHERE "TrabajadorId" = @ana AND "ContratoAccesoId" = @b""",
            ("ana", _ana), ("b", _b));
        if (deLaContratista.EsExitoso)
        {
            estado.Should().Be("PendienteDeConfirmar", "llegó antes la Empresa contratista, y corregir no confirma lo que asignó ella");
            delCliente.Valor.ContratosPorConfirmar.Should().Equal(_b);
        }
        else
        {
            estado.Should().Be("Confirmada", "llegó antes el Cliente empresarial");
            delCliente.Valor.ContratosPorConfirmar.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task El_comando_que_encuentra_el_DNI_en_otro_Trabajador_falla_y_deja_confirmado_su_registro()
    {
        await using var tce = Contexto(_tce.Id, _gestorTce, interceptor: new CuentaTransacciones());

        var resultado = await DarDeAlta(tce).Handle(
            new DarDeAltaTrabajadorContratistaCommand(_a, "Marta", "Soler", DniEva, null, TipoContratacion.CuentaAjena, [_a]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(EscrituraTrabajadorContratistaErrores.DniExistente);
        await NadaCambiaAsync(noGuardados: 1);
    }

    [Fact]
    public async Task Perder_la_respuesta_del_COMMIT_no_repite_la_escritura_ni_gasta_otro_intento()
    {
        var perdida = new PerdidaDeRespuestaDelCommit();
        await using var tce = Contexto(_tce.Id, _gestorTce, interceptor: perdida);

        var enviar = () => DarDeAlta(tce).Handle(
            new DarDeAltaTrabajadorContratistaCommand(_a, "Marta", "Soler", DniEva, null, TipoContratacion.CuentaAjena, [_a]), CancellationToken.None);

        await enviar.Should().ThrowAsync<ConfirmacionDeComandoInciertaException>();
        perdida.Provocada.Should().BeTrue("control: el COMMIT llegó a confirmarse");
        perdida.IntentosDeConfirmacion.Should().Be(1);
        await NadaCambiaAsync(noGuardados: 1);
    }

    [Fact]
    public async Task Un_alta_guardada_cuya_respuesta_se_pierde_queda_una_sola_vez_y_sale_como_incierta()
    {
        var perdida = new PerdidaDeRespuestaDelCommit();
        await using var tce = Contexto(_tce.Id, _gestorTce, interceptor: perdida);

        var enviar = () => DarDeAlta(tce).Handle(
            new DarDeAltaTrabajadorContratistaCommand(_a, "Marta", "Soler", DniLibre, null, TipoContratacion.CuentaAjena, [_a]),
            CancellationToken.None);

        await enviar.Should().ThrowAsync<ConfirmacionDeComandoInciertaException>();
        perdida.Provocada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        (await ContarAsync("""public."Trabajadores" WHERE "Dni" = @dni""", ("dni", DniLibre))).Should().Be(1);
    }

    [Fact]
    public async Task Un_fallo_antes_del_COMMIT_se_repite_y_cuenta_un_solo_intento()
    {
        var fallo = new PerdidaDeRespuestaDelCommit(fallarPrimerIntento: true);
        // La pérdida posterior no interesa aquí.
        fallo.Desarmar();
        await using var tce = Contexto(_tce.Id, _gestorTce, interceptor: fallo);

        var resultado = await DarDeAlta(tce).Handle(
            new DarDeAltaTrabajadorContratistaCommand(_a, "Marta", "Soler", DniEva, null, TipoContratacion.CuentaAjena, [_a]), CancellationToken.None);

        resultado.Error.Should().Be(EscrituraTrabajadorContratistaErrores.DniExistente);
        fallo.IntentosDeConfirmacion.Should().Be(2);
        await NadaCambiaAsync(noGuardados: 1);
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_no_se_da_de_alta_a_nadie()
    {
        (await EjecutarAsync(
            """UPDATE public."Centros" SET "EstaEliminado" = true, "EliminadoEnUtc" = now() WHERE "Id" = (SELECT "CentroId" FROM public."ContratosAcceso" WHERE "Id" = @id)""",
            ("id", _a))).Should().Be(1);
        await using var tce = Contexto(_tce.Id, _gestorTce);

        foreach (var destinos in new Guid[][] { [], [_a] })
            (await DarDeAlta(tce).Handle(new DarDeAltaTrabajadorContratistaCommand(
                _a, "Marta", "Soler", "00000005M", null, TipoContratacion.CuentaAjena, destinos), CancellationToken.None))
                .Error.Should().Be(EscrituraTrabajadorContratistaErrores.CentroDeBaja);
        await NadaCambiaAsync();
    }

    [Fact]
    public async Task La_retirada_que_llega_primero_hace_esperar_al_guardado_en_el_candado_de_la_pareja()
    {
        var version = await VersionAsync(_ana);
        Task<EscrituraTrabajadorLeida>? guardado = null;
        await using var tec = Contexto(_tec.Id, _adminTec, interceptor: new AntesDelCommit(async pid =>
        {
            guardado = CorregirAsync(_a, _ana, version, Ana("Gruista"), [Destino(_b)]);
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, guardado, "la retirada sigue sin confirmar");
            (await EscalarAsync<string>(
                "SELECT string_agg(l.locktype, ',') FROM pg_locks l WHERE NOT l.granted AND @pid = ANY (pg_blocking_pids(l.pid))", ("pid", pid)))
                .Should().Be("advisory", "espera al candado de la pareja, antes de llegar a la fila de la asignación");
        }));

        var retirada = await Retirar(tec).Handle(
            new RetirarTrabajadorContratoAccesoCommand(_anaEnA, EstadoAsignacionTrabajadorContrato.Confirmada),
            CancellationToken.None);

        retirada.EsExitoso.Should().BeTrue(retirada.Error.Mensaje);
        guardado.Should().NotBeNull("la retirada llegó al COMMIT");
        (await guardado!.WaitAsync(Espera)).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        await NadaCambiaAsync();
    }

    [Fact]
    public async Task Una_anonimizacion_en_curso_hace_esperar_a_la_correccion_que_no_devuelve_los_datos()
    {
        var version = await VersionAsync(_ana);
        await using var tec = Contexto(_tec.Id);
        await using var transaccion = await tec.Database.BeginTransactionAsync();
        (await tec.Trabajadores.SingleAsync(t => t.Id == _ana)).Anonimizar(DateTime.UtcNow);
        await tec.SaveChangesAsync();

        var guardado = CorregirAsync(_a, _ana, version, Ana() with { Dni = Nie }, []);
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, Pid(tec), guardado, "la anonimización sigue sin confirmar");
        await transaccion.CommitAsync();

        (await guardado.WaitAsync(Espera)).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await ContarAsync("""public."Trabajadores" WHERE "Id" = @ana AND "AnonimizadoEnUtc" IS NOT NULL AND "Dni" IS NULL""", ("ana", _ana)))
            .Should().Be(1);
        (await RegistrosAsync(_tec.Id, RegistroAuditoria.AccionCorreccionPorCliente)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_limite_cuenta_por_persona_en_todos_los_Tenants_y_por_Tenant_entre_todas_las_personas(bool porPersona)
    {
        // Por persona: sus intentos en otro Tenant. Por Tenant: los de otra persona en este.
        var (tenant, usuario, limite, hace) = porPersona
            ? (_otroTce.Id, _gestorTce, EscrituraTrabajadoresPorTce.LimitePorUsuarioHora, TimeSpan.FromMinutes(50))
            : (_tce.Id, _gestorOtroTce, EscrituraTrabajadoresPorTce.LimitePorTenantDia, TimeSpan.FromHours(23));
        Task IntentosAsync(int cuantos, DateTime cuando) => SembrarIntentosAsync(tenant, usuario, cuantos, cuando);

        await IntentosAsync(limite, DateTime.UtcNow.AddHours(-25));
        await IntentosAsync(limite - 1, DateTime.UtcNow - hace);
        (await AltaAsync(_a, Guid.CreateVersion7(), Datos(DniLibre), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Creado,
            "queda un intento, y los de ayer no cuentan");

        await IntentosAsync(1, DateTime.UtcNow - hace);
        (await AltaAsync(_a, Guid.CreateVersion7(), Datos("00000003A"), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.LimiteDeIntentos);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_intento_sin_confirmar_hace_esperar_al_siguiente_que_ya_lo_cuenta(bool enOtroTenant)
    {
        await SembrarIntentosAsync(_tce.Id, _gestorTce, EscrituraTrabajadoresPorTce.LimitePorUsuarioHora - 1, DateTime.UtcNow.AddMinutes(-5));
        await using var tce = Contexto(_tce.Id, _gestorTce);
        await using var transaccion = await tce.Database.BeginTransactionAsync();
        (await new EscritorTrabajadoresContratistasEnBase(tce)
            .DarDeAltaAsync(_a, Guid.CreateVersion7(), Datos(DniEva), TipoContratacion.CuentaAjena, [], Normal))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.DniExistente, "gasta el último intento");

        var siguiente = enOtroTenant
            ? AltaAsync(_deOtroTce, Guid.CreateVersion7(), Datos(DniEva), [], _otroTce.Id)
            : AltaAsync(_b, Guid.CreateVersion7(), Datos(DniEva), []);
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, Pid(tce), siguiente, "el intento anterior sigue sin confirmar");
        await transaccion.CommitAsync();

        (await siguiente.WaitAsync(Espera)).Respuesta.Should().Be(RespuestaEscrituraTrabajador.LimiteDeIntentos);
    }

    [Fact]
    public async Task Solo_el_runtime_ejecuta_las_funciones_publicas_y_nadie_las_internas()
    {
        async Task<bool> PuedeAsync(string rol, string firma) =>
            await EscalarAsync<bool>("SELECT has_function_privilege(@rol, 'public.' || @firma, 'EXECUTE')", ("rol", rol), ("firma", firma));

        foreach (var firma in EscrituraTrabajadoresPorTce.FirmasPublicas)
        {
            (await PuedeAsync("cae_app_runtime", firma)).Should().BeTrue(firma);
            (await PuedeAsync("cae_app_soporte", firma)).Should().BeFalse(firma);
            (await PuedeAsync("cae_app_aprovisionamiento", firma)).Should().BeFalse(firma);
        }

        foreach (var firma in EscrituraTrabajadoresPorTce.FirmasInternas)
            foreach (var rol in new[] { "cae_app_runtime", "cae_app_soporte", "cae_app_aprovisionamiento" })
                (await PuedeAsync(rol, firma)).Should().BeFalse($"{rol} no llama a {firma}");
    }

    [Fact]
    public async Task La_vuelta_atras_se_puede_repetir_sin_altas_y_se_niega_en_cuanto_hay_una()
    {
        // Crea restaura la función original. Reaplicar también NormalizaIdentidadYProyectaRetirada
        // antes de usar el lector actual, que exige la columna Retirada.
        await using var propietario = Contexto(_tce.Id);
        var migrador = propietario.GetService<IMigrator>();
        // El Down de EP-6 no admite permisos vigentes. Se conserva cada revocación
        // y se repone el permiso en cada Tenant propietario al recuperar el esquema.
        var cuentas = new[] { (_tec.Id, _adminTec), (_otroTec.Id, _adminOtroTec) };
        foreach (var (tenant, usuario) in cuentas)
        {
            await using var origen = Contexto(tenant, usuario);
            var anterior = await origen.ConsentimientosLecturaDocumental.SingleAsync();
            anterior.EmpresaPropiaElegidaId.Should().BeNull();
            anterior.Revocar(usuario, DateTime.UtcNow);
            await origen.SaveChangesAsync();
        }
        await migrador.MigrateAsync("20261229020500_LeeEquivalenciasPorNivel");
        var atras = "BEGIN;\n" + EscrituraTrabajadoresPorTce.Quita + EscrituraTrabajadoresPorTce.Desprotege + "COMMIT;";
        await EjecutarAsync(atras);
        (await ContarAsync("pg_proc WHERE proname = 'app_inbound_tce_alta_trabajador'")).Should().Be(0, "control: la vuelta atrás las quitó");
        await EjecutarAsync("BEGIN;\n" + EscrituraTrabajadoresPorTce.Protege + EscrituraTrabajadoresPorTce.Crea + "COMMIT;");
        await migrador.MigrateAsync();
        foreach (var (tenant, usuario) in cuentas)
        {
            await using var origen = Contexto(tenant, usuario);
            origen.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(usuario, "v1", DateTime.UtcNow));
            await origen.SaveChangesAsync();
        }

        var id = Guid.CreateVersion7();
        (await AltaAsync(_a, id, Datos(DniLibre), [Destino(_a)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Creado);

        (await Assert.ThrowsAsync<PostgresException>(() => EjecutarAsync(atras))).MessageText.Should().Contain("revertir perdería quién lo hizo");
        (await LeerAsync(_a)).Should().ContainSingle(t => t.TrabajadorId == id, "la vuelta atrás negada no quita nada")
            .Which.Retirada.Should().BeFalse();
    }

    // ---- Los comandos, con sus dependencias reales ----

    private Task SembrarIntentosAsync(Guid tenant, Guid usuario, int cuantos, DateTime cuando) => EjecutarAsync(
        """
        INSERT INTO public."RegistrosAuditoria" ("Id", "FechaUtc", "TenantId", "EntidadTipo", "EntidadId", "Accion", "UsuarioId",
                                                 "ActorRealUsuarioId", "ViaAcceso", "TipoActor")
        SELECT gen_random_uuid(), @cuando, @tenant, 'ContratoAcceso', gen_random_uuid(), 'TrabajadorNoGuardado', @usuario, @usuario, 'Normal', 'Persona'
          FROM generate_series(1, @cuantos)
        """, ("cuando", cuando), ("tenant", tenant), ("usuario", usuario), ("cuantos", cuantos));

    private static int Pid(CaeManagerDbContext contexto) => ((NpgsqlConnection)contexto.Database.GetDbConnection()).ProcessID;

    private DarDeAltaTrabajadorContratistaCommandHandler DarDeAlta(CaeManagerDbContext tce)
    {
        var (usuario, alcance, sesion) = DelCliente(tce);
        return new(new AutorizacionInbound(usuario), alcance, sesion, new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_gestorTce)), tce,
            new EscritorTrabajadoresContratistasEnBase(tce), new TransaccionDeComando(tce, alcance), alcance, Encendida());
    }

    [Fact]
    public async Task El_formato_antiguo_del_DNI_no_es_cambio_de_identidad_ni_borra_la_marca()
    {
        await EjecutarAsync("""
            UPDATE public."Trabajadores" SET "Dni" = '12.345.678-z', "MarcaExtranjeroCobrable" = true WHERE "Id" = @ana
            """, ("ana", _ana));
        var version = await VersionAsync(_ana);
        (await CorregirAsync(_a, _ana, version, Ana(), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.SinCambios);
        (await VersionAsync(_ana)).Should().Be(version);
        (await CorregirAsync(_a, _ana, version, Ana("Gruista"), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);
        (await ContarAsync("""public."Trabajadores" WHERE "Id" = @ana AND "Dni" = '12.345.678-z' AND "MarcaExtranjeroCobrable" """, ("ana", _ana)))
            .Should().Be(1);
        var registro = (await RegistrosAsync(_tce.Id, RegistroAuditoria.AccionCorreccionPorCliente)).Single();
        (registro.Antes + registro.Despues).Should().NotContain("Dni").And.NotContain("MarcaExtranjeroCobrable");
    }

    [Fact]
    public async Task El_rechazo_seguido_de_retirada_conserva_el_veto_y_el_otro_contrato()
    {
        (await CorregirAsync(_a, _ana, await VersionAsync(_ana), Ana(), [Destino(_b)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);
        (await DecidirAsync(_anaEnA, confirmar: false)).Should().Be("RechazadaTrasConfirmar");
        await RetirarAsync(_anaEnA);

        var retirada = (await LeerAsync(_a)).Single(t => t.TrabajadorId == _ana);
        retirada.Retirada.Should().BeTrue();
        retirada.Dni.Should().BeNull();
        retirada.Corregible.Should().BeFalse();
        (await CorregirAsync(_b, _ana, await VersionAsync(_ana), Ana(), [Destino(_a)]))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await LeerAsync(_b)).Single(t => t.TrabajadorId == _ana).Corregible.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task La_marca_anterior_solo_consta_en_el_historial_del_Tenant_propietario(bool? marca)
    {
        if (marca.HasValue)
            await EjecutarAsync("""UPDATE public."Trabajadores" SET "MarcaExtranjeroCobrable" = @marca WHERE "Id" = @ana""",
                ("marca", marca.Value), ("ana", _ana));

        (await CorregirAsync(_a, _ana, await VersionAsync(_ana), Ana() with { Dni = Nie }, []))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);

        var propietario = (await RegistrosAsync(_tec.Id, RegistroAuditoria.AccionCorreccionPorCliente)).Single();
        using var antes = System.Text.Json.JsonDocument.Parse(propietario.Antes);
        antes.RootElement.TryGetProperty("MarcaExtranjeroCobrable", out var anterior).Should().Be(marca.HasValue);
        if (marca.HasValue)
            anterior.GetBoolean().Should().Be(marca.Value);

        var beneficiario = (await RegistrosAsync(_tce.Id, RegistroAuditoria.AccionCorreccionPorCliente)).Single();
        beneficiario.Antes.Should().BeEmpty();
        using var despues = System.Text.Json.JsonDocument.Parse(beneficiario.Despues);
        despues.RootElement.GetProperty("Campos").EnumerateArray().Select(c => c.GetString()).Should().Equal("Dni");
        beneficiario.Despues.Should().NotContain("MarcaExtranjeroCobrable");
    }

    [Fact]
    public async Task La_correccion_de_identidad_no_revela_la_marca_comercial_al_Tenant_beneficiario()
    {
        await EjecutarAsync("""UPDATE public."Trabajadores" SET "MarcaExtranjeroCobrable" = true WHERE "Id" = @ana""", ("ana", _ana));

        (await CorregirAsync(_a, _ana, await VersionAsync(_ana), Ana() with { Dni = Nie }, []))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);

        var registro = (await RegistrosAsync(_tce.Id, RegistroAuditoria.AccionCorreccionPorCliente)).Single();
        (registro.Antes + registro.Despues).Should().NotContain("MarcaExtranjeroCobrable").And.NotContain(DniAna).And.NotContain(Nie);
    }

    private CorregirTrabajadorContratistaCommandHandler Corregir(CaeManagerDbContext tce)
    {
        var (usuario, alcance, sesion) = DelCliente(tce);
        return new(new AutorizacionInbound(usuario), alcance, sesion, new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_gestorTce)), tce,
            new EscritorTrabajadoresContratistasEnBase(tce), new TransaccionDeComando(tce, alcance), alcance, Encendida());
    }

    private (CurrentUserServiceFalso Usuario, AlcanceDatosService Alcance, SinSesionPrivilegiada Sesion) DelCliente(CaeManagerDbContext tce)
    {
        var usuario = new CurrentUserServiceFalso(_gestorTce, Roles.Administrador, _tce.Id, papel: PapelActivo.TenantDeOrigen);
        var sesion = new SinSesionPrivilegiada();
        return (usuario, new AlcanceDatosService(tce, usuario, new TenantActualAmbiental { TenantId = _tce.Id }, sesion), sesion);
    }

    private static DisponibilidadEscrituraTrabajadoresContratistas Encendida() => new("Development", () => "true", () => null);

    private AsignarTrabajadorContratoAccesoCommandHandler Asignar(CaeManagerDbContext tec) =>
        new(new PuertaQuePermite(), new SinSesionPrivilegiada(), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_adminTec)),
            new CurrentUserServiceFalso(_adminTec, Roles.Administrador, _tec.Id), new TenantActualAmbiental { TenantId = _tec.Id },
            new CuentaAdministradora(), new LectorContratosVinculadosTecEnBase(tec), tec, new DecisionesTenantTecRepository(tec), tec, tec,
            new BloqueoTrabajadoresAsignablesEnBase(tec), TimeProvider.System);

    private RetirarTrabajadorContratoAccesoCommandHandler Retirar(CaeManagerDbContext tec) =>
        new(new PuertaQuePermite(), new SinSesionPrivilegiada(), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_adminTec)),
            new CurrentUserServiceFalso(_adminTec, Roles.Administrador, _tec.Id), new TenantActualAmbiental { TenantId = _tec.Id },
            new CuentaAdministradora(), new DecisionesTenantTecRepository(tec), new TransaccionDeComando(tec), tec, tec, TimeProvider.System);

    /// <summary>Cuántas transacciones han empezado las dos partes: cada repetición abre otra.</summary>
    private sealed class CuentaTransacciones : DbTransactionInterceptor
    {
        private int _iniciadas;

        public int Iniciadas => Volatile.Read(ref _iniciadas);

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _iniciadas);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class AntesDelCommit(Func<int, Task> ejecutar) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            await ejecutar(((NpgsqlConnection)transaction.Connection!).ProcessID);
            return result;
        }
    }

    /// <summary>La capacidad y la cuenta de la Empresa contratista las prueban <c>DecisionesTenantTecCommandsBajoRuntimeTests</c>.</summary>
    private sealed class PuertaQuePermite : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class CuentaAdministradora : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            ObtenerAsync(cancellationToken);
    }
}
