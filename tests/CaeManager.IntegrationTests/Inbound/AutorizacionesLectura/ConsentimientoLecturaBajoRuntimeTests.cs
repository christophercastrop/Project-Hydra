using CaeManager.Application.Common;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Consentimiento único de lectura documental (B-09a, CA-22, D-5) bajo <c>cae_app_runtime</c> con contexto firmado por Tenant.
/// TCE es el Tenant del Cliente empresarial, dueño de un único contrato de acceso Activo vinculado con TEC; TEC, el Tenant de
/// la Empresa contratista y Tenant propietario de las tres tablas (consentimiento, revocaciones por Tenant TCE y
/// confirmaciones); OTRO, un tercer Tenant que siembra ruido en cada correlación entre Tenants de la función: su propio
/// contrato de acceso Activo vinculado con TEC (con su línea Inbound), su consentimiento sin revocar y su confirmación hacia
/// TCE. Así, si la función dejara de atar el contrato al Tenant TCE del contexto, o el consentimiento o la confirmación al
/// Tenant TEC del contrato, la fila de OTRO abriría una lectura que no existe. La siembra deja la lectura abierta (el
/// control de cada prueba), y cada prueba quita una sola pieza. Lo que prueba la base: un consentimiento revocado o una
/// revocación vigente para el Tenant TCE cortan la lectura, y restablecida vuelve; un contrato que no pasa el gate D10 (el de
/// app_inbound_tenant_contratista_del_contrato) no da lectura, y un Finalizado con cierre real de hoy o futuro sí; la confirmación o el consentimiento de OTRO no valen por los de TEC; sin contexto firmado la función responde
/// 42501, y el Tenant TCE sale del token, no de la GUC; el Tenant TCE no ve ni escribe filas de TEC; Soporte TALVEG sin la coordenada de TEC no las ve; y los
/// disparadores rechazan una fila que nace con su transición hecha y una segunda transición. La condición entre un
/// consentimiento nuevo y una confirmación anterior a él no se prueba: es una decisión de producto pendiente.
/// </summary>
public class ConsentimientoLecturaBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Tenant _otro = new("Tenant de otro Cliente empresarial");
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtro = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private const string PagadorDelTce = "cus_PagadorDelTce";
    private Guid _contrato;
    private Guid _lineaInbound;
    private Guid _consentimiento;
    private Guid _confirmacion;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tec, _otro);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioTce, _tce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioTec, _tec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioOtro, _otro.Id, roles[Roles.Administrador]);

            var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
            var contratistaLocal = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(cliente, contratistaLocal);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del Cliente empresarial");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            var linea = ProductoContratado.Contratar(LineaProductoContratado.Inbound, PagadorDelTce,
                TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);
            contexto.ProductosContratados.Add(linea);
            await contexto.SaveChangesAsync();
            _contrato = contrato.Id;
            _lineaInbound = linea.Id;
        }

        // El Tenant TEC consiente y confirma al Tenant TCE bajo el runtime, como lo hará la aplicación.
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var consentimiento = ConsentimientoLecturaDocumental.Otorgar(_usuarioTec, "v1", DateTime.UtcNow);
            var confirmacion = ConfirmacionTenantTce.Confirmar(_tce.Id, _usuarioTec, DateTime.UtcNow);
            contexto.ConsentimientosLecturaDocumental.Add(consentimiento);
            contexto.ConfirmacionesTenantTce.Add(confirmacion);
            await contexto.SaveChangesAsync();
            _consentimiento = consentimiento.Id;
            _confirmacion = confirmacion.Id;
        }

        // Ruido de OTRO. Su contrato de acceso con TEC y su línea Inbound, con la identidad propietaria como el del Tenant
        // TCE: pasa el gate D10 por sí mismo, así que solo c."TenantId" = v_tce lo deja fuera de la lectura del Tenant TCE.
        await using (var contexto = Contexto(_otro.Id))
        {
            var cliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380210", false, null, null);
            var contratistaLocal = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(cliente, contratistaLocal);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del otro Cliente empresarial");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, PagadorDelTce,
                TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        // Y, bajo el runtime de OTRO, su consentimiento sin revocar y su confirmación hacia el Tenant TCE: solo
        // co."TenantId" = c."TenantContratistaId" y cf."TenantId" = c."TenantContratistaId" impiden que valgan por los de TEC.
        await using (var contexto = Contexto(_otro.Id, _usuarioOtro))
        {
            contexto.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_usuarioOtro, "v1", DateTime.UtcNow));
            contexto.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_tce.Id, _usuarioOtro, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Un_consentimiento_revocado_no_da_lectura_y_su_revocacion_es_definitiva()
    {
        (await TenantsTecConLecturaAsync()).Should().Equal([_tec.Id],
            "control: consentimiento sin revocar, confirmación vigente y un contrato que pasa el gate D10");

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var consentimiento = await contexto.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await TenantsTecConLecturaAsync()).Should().BeEmpty("el Tenant TEC revocó su consentimiento");
        var segunda = await FallaComoTecAsync(
            """UPDATE public."ConsentimientosLecturaDocumental" SET "RevocadoEnUtc" = now() WHERE "Id" = @id""",
            new NpgsqlParameter("id", _consentimiento));
        segunda.SqlState.Should().Be(PostgresErrorCodes.CheckViolation, "el disparador rechaza una segunda transición");
        segunda.MessageText.Should().Contain("ya no cambia");
    }

    [Fact]
    public async Task Una_revocacion_vigente_para_el_Tenant_TCE_quita_la_lectura_y_restablecida_la_devuelve()
    {
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            contexto.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_otro.Id, _usuarioTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }
        (await TenantsTecConLecturaAsync()).Should().Equal([_tec.Id], "la revocación es para otro Tenant TCE");

        var revocacion = RevocacionLecturaTenantTce.Revocar(_tce.Id, _usuarioTec, DateTime.UtcNow);
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            contexto.RevocacionesLecturaTenantTce.Add(revocacion);
            await contexto.SaveChangesAsync();
        }
        (await TenantsTecConLecturaAsync()).Should().BeEmpty("el Tenant TEC revocó la lectura a este Tenant TCE");

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var vigente = await contexto.RevocacionesLecturaTenantTce.SingleAsync(r => r.Id == revocacion.Id);
            vigente.Restablecer(_usuarioTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }
        (await TenantsTecConLecturaAsync()).Should().Equal([_tec.Id], "restablecida, la revocación ya no corta la lectura");

        var segunda = await FallaComoTecAsync(
            """UPDATE public."RevocacionesLecturaTenantTce" SET "RestablecidaEnUtc" = now() WHERE "Id" = @id""",
            new NpgsqlParameter("id", revocacion.Id));
        segunda.SqlState.Should().Be(PostgresErrorCodes.CheckViolation, "el disparador rechaza una segunda transición");
        segunda.MessageText.Should().Contain("ya no cambia");
    }

    [Theory]
    [InlineData("pendiente de confirmar")]
    [InlineData("suspendido")]
    [InlineData("finalizado ayer")]
    [InlineData("cierre real ayer en un Activo")]
    [InlineData("eliminado")]
    [InlineData("empieza mañana")]
    [InlineData("terminó ayer")]
    [InlineData("sin línea Inbound")]
    public async Task Un_contrato_que_no_pasa_el_gate_D10_no_da_lectura(string caso)
    {
        (await TenantsTecConLecturaAsync()).Should().Equal([_tec.Id], "control: el mismo contrato, antes de quitarle la pieza");

        await using var lectura = Contexto(_tce.Id, _usuarioTce);
        await using var transaccion = await lectura.Database.BeginTransactionAsync();
        var hoy = await DiaDeLecturaAsync(lectura);
        await using (var contexto = Contexto(_tce.Id))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
            switch (caso)
            {
                case "pendiente de confirmar":
                    // El dominio no vuelve a pendiente: el estado que tendría un contrato que el Tenant TCE aún no confirmó.
                    await contexto.Database.ExecuteSqlRawAsync(
                        """UPDATE public."ContratosAcceso" SET "Estado" = 'PendienteDeConfirmar' WHERE "Id" = @id""",
                        new NpgsqlParameter("id", _contrato));
                    break;
                case "suspendido":
                    contrato.Suspender();
                    break;
                case "finalizado ayer":
                    contrato.Finalizar(hoy.AddDays(-1));
                    break;
                case "cierre real ayer en un Activo":
                    // Solo el cierre, con el Estado en Activo (lo que deja el Cerrar de la ranura anterior): fija el
                    // predicado del cierre real por sí solo, sin el filtro de estado.
                    (await contexto.Database.ExecuteSqlRawAsync(
                        """UPDATE public."ContratosAcceso" SET "FechaCierreReal" = @dia WHERE "Id" = @id AND "Estado" = 'Activo'""",
                        new NpgsqlParameter("dia", hoy.AddDays(-1)), new NpgsqlParameter("id", _contrato))).Should().Be(1);
                    break;
                case "eliminado":
                    contrato.MarcarComoEliminado(_usuarioTce);
                    break;
                case "empieza mañana":
                    await contexto.Database.ExecuteSqlRawAsync(
                        """UPDATE public."ContratosAcceso" SET "FechaInicio" = @dia WHERE "Id" = @id""",
                        new NpgsqlParameter("dia", hoy.AddDays(1)), new NpgsqlParameter("id", _contrato));
                    break;
                case "terminó ayer":
                    await contexto.Database.ExecuteSqlRawAsync(
                        """UPDATE public."ContratosAcceso" SET "FechaFin" = @dia WHERE "Id" = @id""",
                        new NpgsqlParameter("dia", hoy.AddDays(-1)), new NpgsqlParameter("id", _contrato));
                    break;
                case "sin línea Inbound":
                    var linea = await contexto.ProductosContratados.SingleAsync(p => p.Id == _lineaInbound);
                    linea.Finalizar(DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(caso), caso, null);
            }
            await contexto.SaveChangesAsync();
        }

        (await TenantsTecConLecturaAsync(lectura)).Should().BeEmpty(
            $"{caso}: con consentimiento y confirmación vigentes, el contrato que no pasa el D10 no da lectura");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Un_contrato_Finalizado_con_cierre_real_de_hoy_o_futuro_da_lectura(int diasHastaElCierre)
    {
        // El mismo gate que la lectura de Documentos entre Tenants: el cierre real es inclusivo.
        await FuncionesInboundSinConsumidorDePrueba.ConcederAlRuntimeAsync(_cadena, FuncionesInboundSinConsumidorDePrueba.TenantsTecConLectura);
        await using var lectura = Contexto(_tce.Id, _usuarioTce);
        await using var transaccion = await lectura.Database.BeginTransactionAsync();
        var hoy = await DiaDeLecturaAsync(lectura);
        await using (var contexto = Contexto(_tce.Id))
        {
            (await contexto.Database.ExecuteSqlRawAsync(
                """UPDATE public."ContratosAcceso" SET "Estado" = 'Finalizado', "FechaCierreReal" = @dia WHERE "Id" = @id""",
                new NpgsqlParameter("dia", hoy.AddDays(diasHastaElCierre)), new NpgsqlParameter("id", _contrato))).Should().Be(1);
        }

        (await TenantsTecConLecturaAsync(lectura)).Should().Equal([_tec.Id], $"Finalizado con cierre real dentro de {diasHastaElCierre} días");
    }

    [Fact]
    public async Task El_Tenant_TCE_no_ve_ninguna_fila_del_Tenant_TEC_en_las_tres_tablas()
    {
        // Una revocación que nombra a OTRO y otra que nombra al propio Tenant TCE: tampoco esa le es visible.
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            contexto.RevocacionesLecturaTenantTce.AddRange(
                RevocacionLecturaTenantTce.Revocar(_otro.Id, _usuarioTec, DateTime.UtcNow),
                RevocacionLecturaTenantTce.Revocar(_tce.Id, _usuarioTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        foreach (var (tabla, filasDelTec) in new[]
                 {
                     ("ConsentimientosLecturaDocumental", 1), ("ConfirmacionesTenantTce", 1), ("RevocacionesLecturaTenantTce", 2),
                 })
        {
            (await ContarComoAsync(_tec.Id, _usuarioTec, tabla)).Should().Be(filasDelTec, $"control: {tabla} en el Tenant TEC");
            (await ContarComoAsync(_tce.Id, _usuarioTce, tabla)).Should().Be(0,
                $"{tabla}: la única política es la del Tenant propietario, aunque la fila nombre al Tenant TCE");
        }
    }

    [Fact]
    public async Task Sin_la_confirmacion_vigente_del_Tenant_TEC_no_lee_aunque_OTRO_confirme_al_Tenant_TCE()
    {
        (await TenantsTecConLecturaAsync()).Should().Equal([_tec.Id], "control: la confirmación del Tenant TEC está vigente");

        // El Tenant TEC cambia de decisión: sustituye su Confirmado y deja vigente un Rechazado. OTRO sigue con su
        // consentimiento y su confirmación hacia el Tenant TCE, que no son del Tenant TEC del contrato.
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var vigente = await contexto.ConfirmacionesTenantTce.SingleAsync(c => c.Id == _confirmacion);
            var rechazo = vigente.CambiarDecision(_usuarioTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
            contexto.ConfirmacionesTenantTce.Add(rechazo);
            await contexto.SaveChangesAsync();
        }

        (await TenantsTecConLecturaAsync()).Should().BeEmpty(
            "la confirmación que vale es la del Tenant TEC del contrato; la de OTRO hacia el Tenant TCE no abre su lectura");
    }

    [Fact]
    public async Task Sin_consumidor_el_runtime_no_la_ejecuta_ni_con_contexto_firmado_y_con_EXECUTE_si()
    {
        // Sin EXECUTE desde EndureceFuncionesDefinerInbound: el mismo contexto firmado que lee abajo recibe 42501.
        var excepcion = await Assert.ThrowsAsync<PostgresException>(() => TenantsTecConLecturaAsync(conceder: false));
        excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        excepcion.MessageText.Should().NotContain("Sin contexto firmado", "lo niega el privilegio, no la comprobación del contexto");

        (await TenantsTecConLecturaAsync()).Should().Equal([_tec.Id], "control: con EXECUTE concedido en esta base, la misma llamada lee");
    }

    [Fact]
    public async Task Sin_contexto_firmado_la_funcion_responde_42501()
    {
        await FuncionesInboundSinConsumidorDePrueba.ConcederAlRuntimeAsync(_cadena, FuncionesInboundSinConsumidorDePrueba.TenantsTecConLectura);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena), n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = _tce.Id });
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");

        (await FluentActions.Awaiting(() => contexto.Database.SqlQueryRaw<Guid>(
                    """SELECT "TenantTecId" AS "Value" FROM public.app_inbound_tce_tenants_tec_con_lectura()""").ToListAsync())
                .Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "«sin contexto» no es «sin lectura»");
    }

    [Fact]
    public async Task Con_el_token_de_otro_Tenant_no_hay_lectura_aunque_la_GUC_diga_el_Tenant_TCE()
    {
        // El token es de OTRO, que también tiene un contrato Activo vinculado con el Tenant TEC, pero el Tenant TEC no lo
        // confirmó. La conexión puede escribir app.tenant_id, pero no firmar el contexto.
        await FuncionesInboundSinConsumidorDePrueba.ConcederAlRuntimeAsync(_cadena, FuncionesInboundSinConsumidorDePrueba.TenantsTecConLectura);
        await using var contexto = Contexto(_otro.Id, _usuarioOtro);
        await contexto.Database.OpenConnectionAsync();
        await contexto.Database.ExecuteSqlAsync($"SELECT set_config('app.tenant_id', {_tce.Id.ToString()}, false)");
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_setting('app.tenant_id') AS \"Value\"").SingleAsync())
            .Should().Be(_tce.Id.ToString(), "control: la GUC quedó con el Tenant TCE");

        (await contexto.Database.SqlQueryRaw<Guid>(
                """SELECT "TenantTecId" AS "Value" FROM public.app_inbound_tce_tenants_tec_con_lectura()""").ToListAsync())
            .Should().BeEmpty("el Tenant TCE sale del token firmado, no de la GUC");
        (await TenantsTecConLecturaAsync()).Should().Equal([_tec.Id], "control: con su propio token, el Tenant TCE sí lee");
    }

    [Fact]
    public async Task El_Tenant_TCE_no_inserta_ni_actualiza_filas_del_Tenant_TEC()
    {
        Guid revocacionDeOtro;
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var revocacion = RevocacionLecturaTenantTce.Revocar(_otro.Id, _usuarioTec, DateTime.UtcNow);
            contexto.RevocacionesLecturaTenantTce.Add(revocacion);
            await contexto.SaveChangesAsync();
            revocacionDeOtro = revocacion.Id;
        }

        // Fabricar su propia lectura: el consentimiento y, sobre todo, la confirmación del Tenant TEC hacia él.
        // Cada comando recibe exactamente los parámetros que usa: el consentimiento no nombra al Tenant TCE.
        var altas = new[]
        {
            ("""
             INSERT INTO public."ConsentimientosLecturaDocumental" ("Id", "TenantId", "OtorgadoPorUsuarioId", "OtorgadoEnUtc", "VersionTexto")
             VALUES (gen_random_uuid(), @tec, @usuario, now(), 'v1')
             """, false),
            ("""
             INSERT INTO public."ConfirmacionesTenantTce" ("Id", "TenantId", "TenantTceId", "Estado", "DecididaPorUsuarioId", "DecididaEnUtc")
             VALUES (gen_random_uuid(), @tec, @tce, 'Confirmado', @usuario, now())
             """, true),
            ("""
             INSERT INTO public."RevocacionesLecturaTenantTce" ("Id", "TenantId", "TenantTceId", "RevocadaPorUsuarioId", "RevocadaEnUtc")
             VALUES (gen_random_uuid(), @tec, @tce, @usuario, now())
             """, true),
        };
        foreach (var (alta, nombraAlTce) in altas)
        {
            var parametros = new List<NpgsqlParameter> { new("tec", _tec.Id), new("usuario", _usuarioTce) };
            if (nombraAlTce)
                parametros.Add(new("tce", _tce.Id));
            var excepcion = await FallaComoAsync(_tce.Id, _usuarioTce, alta, [.. parametros]);
            excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, $"WITH CHECK de aislamiento_tenant: {alta}");
        }

        // Las columnas de la transición sí están concedidas al runtime: la fila del Tenant TEC no existe para él.
        var transiciones = new (string Sql, Guid Id)[]
        {
            ("""UPDATE public."ConsentimientosLecturaDocumental" SET "RevocadoEnUtc" = now(), "RevocadoPorUsuarioId" = @usuario WHERE "Id" = @id""", _consentimiento),
            ("""UPDATE public."ConfirmacionesTenantTce" SET "SustituidaEnUtc" = now(), "SustituidaPorUsuarioId" = @usuario WHERE "Id" = @id""", _confirmacion),
            ("""UPDATE public."RevocacionesLecturaTenantTce" SET "RestablecidaEnUtc" = now(), "RestablecidaPorUsuarioId" = @usuario WHERE "Id" = @id""", revocacionDeOtro),
        };
        foreach (var (sql, id) in transiciones)
            (await EjecutarComoAsync(_tce.Id, _usuarioTce, sql,
                new NpgsqlParameter("usuario", _usuarioTce), new NpgsqlParameter("id", id))).Should().Be(0, sql);

        // Ni mover una fila de Tenant: la columna no está concedida.
        (await FallaComoAsync(_tce.Id, _usuarioTce,
                """UPDATE public."ConsentimientosLecturaDocumental" SET "TenantId" = @tce WHERE "Id" = @id""",
                new NpgsqlParameter("tce", _tce.Id), new NpgsqlParameter("id", _consentimiento)))
            .SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        foreach (var tabla in Tablas)
            (await ContarComoAsync(_tec.Id, _usuarioTec, tabla)).Should().Be(1, $"{tabla}: nada se añadió al Tenant TEC");
        (await ContarComoAsync(_tec.Id, _usuarioTec, "ConsentimientosLecturaDocumental", "\"RevocadoEnUtc\" IS NULL")).Should().Be(1);
        (await ContarComoAsync(_tec.Id, _usuarioTec, "ConfirmacionesTenantTce", "\"SustituidaEnUtc\" IS NULL")).Should().Be(1);
        (await ContarComoAsync(_tec.Id, _usuarioTec, "RevocacionesLecturaTenantTce", "\"RestablecidaEnUtc\" IS NULL")).Should().Be(1);
        (await TenantsTecConLecturaAsync()).Should().Equal([_tec.Id], "la lectura sigue como la dejó el Tenant TEC");
    }

    [Fact]
    public async Task El_runtime_no_puede_cambiar_la_eleccion_ni_consentir_por_una_contraparte_o_una_Empresa_ajena()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var contraparte = Empresa.CrearComoContraparte("Empresa contraparte", "B10380236");
        tec.Empresas.Add(contraparte);
        await tec.SaveChangesAsync();
        var cambio = await FallaComoTecAsync(
            """UPDATE public."ConsentimientosLecturaDocumental" SET "EmpresaId" = @empresa WHERE "Id" = @id""",
            new NpgsqlParameter("empresa", contraparte.Id), new NpgsqlParameter("id", _consentimiento));
        cambio.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        (await tec.ConsentimientosLecturaDocumental.SingleAsync()).Revocar(_usuarioTec, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        await using var tce = Contexto(_tce.Id, _usuarioTce);
        var ajena = await tce.Empresas.Where(e => e.EsPropia).Select(e => e.Id).SingleAsync();
        foreach (var id in new[] { contraparte.Id, ajena })
        {
            var rechazo = await FallaComoTecAsync("""
                INSERT INTO public."ConsentimientosLecturaDocumental"
                    ("Id","TenantId","OtorgadoPorUsuarioId","OtorgadoEnUtc","VersionTexto","EmpresaId")
                VALUES (gen_random_uuid(), @tec, @usuario, now(), 'v1', @empresa)
                """, new NpgsqlParameter("tec", _tec.Id), new NpgsqlParameter("usuario", _usuarioTec), new NpgsqlParameter("empresa", id));
            rechazo.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            rechazo.MessageText.Should().Contain("Empresa propia");
        }
    }

    [Fact]
    public async Task Ninguna_fila_nace_con_su_transicion_hecha()
    {
        // Sin el disparador, las tres altas pasarían: los CHECK de pares y de orden se cumplen y los índices únicos filtrados
        // no ven una fila que nace revocada, restablecida o sustituida.
        // El Tenant TCE nombrado es el otro, para que la confirmación tampoco choque con la vigente de la siembra.
        var altas = new (string Sql, string Mensaje)[]
        {
            ("""
             INSERT INTO public."ConsentimientosLecturaDocumental"
                 ("Id", "TenantId", "OtorgadoPorUsuarioId", "OtorgadoEnUtc", "VersionTexto", "RevocadoPorUsuarioId", "RevocadoEnUtc")
             VALUES (gen_random_uuid(), @tec, @usuario, now(), 'v1', @usuario, now())
             """, "nace sin revocar"),
            ("""
             INSERT INTO public."RevocacionesLecturaTenantTce"
                 ("Id", "TenantId", "TenantTceId", "RevocadaPorUsuarioId", "RevocadaEnUtc", "RestablecidaPorUsuarioId", "RestablecidaEnUtc")
             VALUES (gen_random_uuid(), @tec, @tce, @usuario, now(), @usuario, now())
             """, "nace vigente"),
            ("""
             INSERT INTO public."ConfirmacionesTenantTce"
                 ("Id", "TenantId", "TenantTceId", "Estado", "DecididaPorUsuarioId", "DecididaEnUtc", "SustituidaPorUsuarioId", "SustituidaEnUtc")
             VALUES (gen_random_uuid(), @tec, @tce, 'Confirmado', @usuario, now(), @usuario, now())
             """, "nace vigente"),
        };
        foreach (var (sql, mensaje) in altas)
        {
            var parametros = new List<NpgsqlParameter> { new("tec", _tec.Id), new("usuario", _usuarioTec) };
            if (sql.Contains("@tce", StringComparison.Ordinal))
                parametros.Add(new("tce", _otro.Id));
            var excepcion = await FallaComoTecAsync(sql, [.. parametros]);
            excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation, sql);
            excepcion.MessageText.Should().Contain(mensaje);
        }

        foreach (var (tabla, filas) in new[] { ("ConsentimientosLecturaDocumental", 1), ("ConfirmacionesTenantTce", 1), ("RevocacionesLecturaTenantTce", 0) })
            (await ContarComoAsync(_tec.Id, _usuarioTec, tabla)).Should().Be(filas, $"{tabla}: solo la siembra");
    }

    [Fact]
    public async Task Soporte_TALVEG_sin_la_coordenada_del_Tenant_TEC_no_lee_sus_filas()
    {
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            contexto.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_otro.Id, _usuarioTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        // Sin Sesión Privilegiada el contexto firmado no lleva el Tenant TEC: ninguno, o el de otro Tenant. El control con el
        // Tenant TEC es la coordenada que solo abre una Sesión Privilegiada; esta prueba no abre una real.
        foreach (var tabla in Tablas)
        {
            (await ContarComoSoporteAsync(null, tabla)).Should().Be(0, $"{tabla}: contexto firmado sin Tenant");
            (await ContarComoSoporteAsync(_tce.Id, tabla)).Should().Be(0, $"{tabla}: contexto firmado del Tenant TCE");
            (await ContarComoSoporteAsync(_tec.Id, tabla)).Should().Be(1, $"control: {tabla} con la coordenada del Tenant TEC");
        }
    }

    private static readonly string[] Tablas = ["ConsentimientosLecturaDocumental", "ConfirmacionesTenantTce", "RevocacionesLecturaTenantTce"];

    // La función está sin consumidor y sin EXECUTE: sus reglas se fijan con EXECUTE concedido en esta base
    // (FuncionesInboundSinConsumidorDePrueba), salvo en la prueba que fija el 42501.
    private async Task<List<Guid>> TenantsTecConLecturaAsync(bool conceder = true)
    {
        if (conceder)
            await FuncionesInboundSinConsumidorDePrueba.ConcederAlRuntimeAsync(_cadena, FuncionesInboundSinConsumidorDePrueba.TenantsTecConLectura);
        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        return await TenantsTecConLecturaAsync(contexto);
    }

    // El now() de la función queda fijado al inicio de la transacción de lectura.
    private static Task<DateOnly> DiaDeLecturaAsync(CaeManagerDbContext lectura) =>
        lectura.Database.SqlQueryRaw<DateOnly>("SELECT (now() AT TIME ZONE 'Europe/Madrid')::date AS \"Value\"").SingleAsync();

    private static Task<List<Guid>> TenantsTecConLecturaAsync(CaeManagerDbContext lectura) =>
        lectura.Database.SqlQueryRaw<Guid>(
            """SELECT "TenantTecId" AS "Value" FROM public.app_inbound_tce_tenants_tec_con_lectura()""").ToListAsync();

    private async Task<int> EjecutarComoAsync(Guid tenant, Guid usuario, string sql, params NpgsqlParameter[] parametros)
    {
        await using var contexto = Contexto(tenant, usuario);
        return await contexto.Database.ExecuteSqlRawAsync(sql, parametros);
    }

    private async Task<PostgresException> FallaComoAsync(Guid tenant, Guid usuario, string sql, params NpgsqlParameter[] parametros) =>
        (await FluentActions.Awaiting(() => EjecutarComoAsync(tenant, usuario, sql, parametros))
            .Should().ThrowAsync<PostgresException>()).Which;

    private Task<PostgresException> FallaComoTecAsync(string sql, params NpgsqlParameter[] parametros) =>
        FallaComoAsync(_tec.Id, _usuarioTec, sql, parametros);

    // Cuenta con RLS, sin el filtro global de EF: SQL directo bajo el runtime con el contexto firmado del Tenant dado.
    private async Task<long> ContarComoAsync(Guid tenant, Guid usuario, string tabla, string? filtro = null)
    {
        Tablas.Should().Contain(tabla);
        await using var contexto = Contexto(tenant, usuario);
        await contexto.Database.OpenConnectionAsync();
        await using var comando = new NpgsqlCommand(
            $"SELECT count(*) FROM public.\"{tabla}\"" + (filtro is null ? "" : $" WHERE {filtro}"),
            (NpgsqlConnection)contexto.Database.GetDbConnection());
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private async Task<long> ContarComoSoporteAsync(Guid? tenant, string tabla)
    {
        Tablas.Should().Contain(tabla);
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant);
        await using (var rol = new NpgsqlCommand("SET ROLE cae_app_soporte;", conexion))
            await rol.ExecuteNonQueryAsync();
        await using var comando = new NpgsqlCommand($"SELECT count(*) FROM public.\"{tabla}\"", conexion);
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra y cambios de control). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.Administrador, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
