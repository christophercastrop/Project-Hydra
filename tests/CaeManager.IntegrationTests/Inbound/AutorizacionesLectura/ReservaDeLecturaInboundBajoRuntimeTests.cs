using CaeManager.Application.Common;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using NpgsqlTypes;
using CaeManager.IntegrationTests.Operaciones;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Traza confirmada antes de entregar datos, PR 1: <c>app_inbound_reservar_lectura</c> bajo <c>cae_app_runtime</c> con contexto
/// firmado, llamada por SQL; el EXECUTE del runtime llega con su primer lector en la PR 2 (<c>AnadeLecturaAsignacionesConTestigo</c>,
/// cuyas pruebas están en AsignacionesDelContratoTceBajoRuntimeTests). TCE es el Tenant del Cliente empresarial y dueño del
/// contrato de acceso; TEC, el Tenant de la Empresa contratista, propietario de la traza, de los Documentos y de las
/// asignaciones; OTRO_TCE, un tercer Tenant con su propio contrato vinculado con TEC. La siembra abre el gate C1 a C3 para los
/// dos Tenants TCE, asigna a Ana al contrato de TCE (por confirmar) y da a TEC un Documento de su Empresa propia única y otro
/// de Ana.
/// </summary>
public class ReservaDeLecturaInboundBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Tenant _otroTce = new("Tenant de otro Cliente empresarial");
    private readonly Guid _gestorTce = Guid.NewGuid();
    private readonly Guid _adminTec = Guid.NewGuid();
    private readonly Guid _adminOtroTce = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private const string Pagador = "cus_PagadorReservaDeLecturaInbound";

    private Guid _contrato;
    private Guid _deOtroTce;
    private Guid _ana;
    private Guid _consentimiento;
    private Guid _documentoEmpresa;
    private Guid _documentoAna;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tec, _otroTce);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _gestorTce, _tce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _adminTec, _tec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _adminOtroTce, _otroTce.Id, roles[Roles.Administrador]);
            _contrato = await ContratoVinculadoAsync(contexto, "Cliente empresarial propia", "B10380186", "Centro de trabajo");
        }

        await using (var contexto = Contexto(_otroTce.Id))
            _deOtroTce = await ContratoVinculadoAsync(contexto, "Empresa propia de OTRO_TCE", "B10380210", "Centro de OTRO_TCE");

        Guid trabajadorAna;
        await using (var contexto = Contexto(_tec.Id))
        {
            var propia = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.Add(propia);
            var deEmpresa = new TipoDocumento("Seguro de responsabilidad civil", null, false, 1, AmbitoAplicacion.Empresa,
                sensibilidad: SensibilidadDocumental.SinDatosPersonales);
            var deTrabajador = new TipoDocumento("Formación PRL", null, false, 2, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            contexto.TiposDocumento.AddRange(deEmpresa, deTrabajador);
            await contexto.SaveChangesAsync();
            var ana = Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z");
            contexto.Trabajadores.Add(ana);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            var documentos = new[]
            {
                Documento.DeEmpresa(propia.Id, deEmpresa.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "y/empresa.pdf"),
                Documento.DeTrabajador(ana.Id, deTrabajador.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "y/ana.pdf"),
            };
            contexto.Documentos.AddRange(documentos);
            await contexto.SaveChangesAsync();
            (trabajadorAna, _documentoEmpresa, _documentoAna) = (ana.Id, documentos[0].Id, documentos[1].Id);
        }

        // TEC, bajo el runtime: consiente, confirma a TCE y a OTRO_TCE, y asigna a Ana, por confirmar.
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            var consentimiento = ConsentimientoLecturaDocumental.Otorgar(_adminTec, "v1", DateTime.UtcNow, await contexto.Empresas.Where(e => e.EsPropia && !e.EstaEliminado).Select(e => e.Id).SingleAsync());
            contexto.ConsentimientosLecturaDocumental.Add(consentimiento);
            contexto.ConfirmacionesTenantTce.AddRange(
                ConfirmacionTenantTce.Confirmar(_tce.Id, _adminTec, DateTime.UtcNow),
                ConfirmacionTenantTce.Confirmar(_otroTce.Id, _adminTec, DateTime.UtcNow));
            var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, _contrato, await CentroDelContratoAsync(_contrato), trabajadorAna, _adminTec, DateTime.UtcNow);
            contexto.AsignacionesTrabajadorContratoAcceso.Add(asignacion);
            await contexto.SaveChangesAsync();
            (_ana, _consentimiento) = (asignacion.Id, consentimiento.Id);
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Theory]
    [InlineData("Listado")]
    [InlineData("Perfiles")]
    [InlineData("Asignaciones")]
    public async Task En_autocommit_la_reserva_deja_una_traza_confirmada_sin_consumir_con_su_testigo(string tipo)
    {
        // Listado y Perfiles aún no tienen v2: su forma de traza se fija con la reserva de la PR 1 en esta base.
        if (tipo != "Asignaciones")
            await ConLaReservaDeLaPr1Async();
        var testigo = await ReservarAsync(_tce.Id, _gestorTce, tipo, _contrato, null);

        testigo.Should().NotBeNull("el gate C1 a C3 está abierto para TCE");
        var traza = await ReservaAsync(testigo!.Value);
        traza.Should().NotBeNull("la traza es la fila del testigo");
        (traza!.TenantId, traza.Tipo, traza.DocumentoId, traza.ContratoAccesoId, traza.TenantLectorId, traza.TenantOrigenLectorId,
                traza.UsuarioId, traza.ConsentimientoId, traza.AutorizacionId)
            .Should().Be((_tec.Id, tipo, (Guid?)null, _contrato, _tce.Id, (Guid?)null, _gestorTce, (Guid?)_consentimiento, (Guid?)null),
                "la traza vive en el Tenant TEC, con el Tenant lector y el usuario del contexto firmado");
        traza.XidReserva.Should().NotBeNullOrEmpty();
        traza.EstadoXid.Should().Be("committed", "la llamada en autocommit confirma su propia transacción");
        traza.Consumida.Should().BeFalse("la reserva nace sin consumir");
        (await TrazasAsync()).Should().ContainSingle("una reserva, una fila");
    }

    [Fact]
    public async Task Dentro_de_la_transaccion_la_xid_de_la_reserva_esta_en_curso_y_fuera_confirmada()
    {
        Guid testigo;
        string xidPropia;
        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            await contexto.Database.OpenConnectionAsync();
            await using (var transaccion = await contexto.Database.BeginTransactionAsync())
            {
                testigo = (await ReservarAsync(contexto, "Asignaciones", _contrato, null))!.Value;
                xidPropia = await EscalarAsync(contexto, "SELECT pg_current_xact_id()::text AS \"Value\"");
                (await EscalarAsync(contexto, "SELECT pg_xact_status(pg_current_xact_id())::text AS \"Value\""))
                    .Should().Be("in progress", "dentro de la transacción que reservó");
                (await EstadoXidAsync(xidPropia)).Should().Be("in progress", "también visto desde otra sesión");
                (await ReservaAsync(testigo)).Should().BeNull("otra sesión no ve la reserva sin confirmar");
                await transaccion.CommitAsync();
            }
        }

        var traza = await ReservaAsync(testigo);
        traza.Should().NotBeNull();
        traza!.XidReserva.Should().Be(xidPropia, "la traza lleva la xid de la transacción que la insertó");
        traza.EstadoXid.Should().Be("committed", "fuera, ya confirmada");
        traza.Consumida.Should().BeFalse();
    }

    [Fact]
    public async Task Si_la_transaccion_de_la_reserva_hace_rollback_no_queda_testigo()
    {
        Guid testigo;
        string xidPropia;
        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            await contexto.Database.OpenConnectionAsync();
            await using var transaccion = await contexto.Database.BeginTransactionAsync();
            testigo = (await ReservarAsync(contexto, "Asignaciones", _contrato, null))!.Value;
            xidPropia = await EscalarAsync(contexto, "SELECT pg_current_xact_id()::text AS \"Value\"");
            await transaccion.RollbackAsync();
        }

        (await ReservaAsync(testigo)).Should().BeNull("el rollback se lleva la traza y el testigo juntos");
        (await EstadoXidAsync(xidPropia)).Should().Be("aborted");
        (await TrazasAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Con_un_usuario_de_un_Operador_CAE_externo_la_reserva_guarda_su_Tenant_de_origen()
    {
        var operadorExterno = Guid.NewGuid();
        Guid? testigo;
        await using (var contexto = Contexto(_tce.Id, _gestorTce, tenantOrigen: operadorExterno))
            testigo = await ReservarAsync(contexto, "Asignaciones", _contrato, null);

        testigo.Should().NotBeNull("control: el gate está abierto para el Tenant beneficiario");
        var traza = await ReservaAsync(testigo!.Value);
        traza.Should().NotBeNull();
        (traza!.TenantLectorId, traza.TenantOrigenLectorId, traza.UsuarioId).Should().Be((_tce.Id, (Guid?)operadorExterno, _gestorTce),
            "el Tenant lector es el Tenant beneficiario sobre el que opera; el de origen, el del Operador CAE externo del usuario");
    }

    [Fact]
    public async Task Con_synchronous_commit_off_la_reserva_lo_sube_a_local_hasta_el_final_de_la_transaccion()
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        await contexto.Database.OpenConnectionAsync();
        await contexto.Database.ExecuteSqlRawAsync("SET synchronous_commit = off");
        await using (var transaccion = await contexto.Database.BeginTransactionAsync())
        {
            (await EscalarAsync(contexto, "SELECT current_setting('synchronous_commit') AS \"Value\"")).Should().Be("off", "control: la sesión lo tiene apagado");
            (await ReservarAsync(contexto, "Asignaciones", _contrato, null)).Should().NotBeNull();
            (await EscalarAsync(contexto, "SELECT current_setting('synchronous_commit') AS \"Value\""))
                .Should().Be("local", "el cambio sobrevive a la salida de la función y llega al commit de la reserva");
            await transaccion.CommitAsync();
        }

        (await EscalarAsync(contexto, "SELECT current_setting('synchronous_commit') AS \"Value\""))
            .Should().Be("off", "es local a la transacción: la sesión vuelve a su valor");
        (await ReservarAsync(contexto, "Asignaciones", Guid.NewGuid(), null)).Should().BeNull();
        (await EscalarAsync(contexto, "SELECT current_setting('synchronous_commit') AS \"Value\""))
            .Should().Be("off", "sin gate no hay inserción y no lo toca");
    }

    [Fact]
    public async Task Sin_contexto_firmado_la_reserva_responde_42501()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var reservar = new NpgsqlCommand("SELECT public.app_inbound_reservar_lectura('Listado', @contrato, NULL)", conexion);
        reservar.Parameters.AddWithValue("contrato", _contrato);

        var excepcion = await Assert.ThrowsAsync<PostgresException>(() => reservar.ExecuteScalarAsync());

        excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        excepcion.MessageText.Should().Contain("Sin contexto firmado", "con EXECUTE, lo niega la comprobación del contexto");
        (await TrazasAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_actor_sin_autorizacion_no_obtiene_testigo_ni_deja_traza()
    {
        (await ReservarAsync(_otroTce.Id, _adminOtroTce, "Asignaciones", _contrato, null)).Should().BeNull("el contrato no es de OTRO_TCE");
        (await ReservarAsync(_tce.Id, _gestorTce, "Asignaciones", _deOtroTce, null)).Should().BeNull("el contrato es de OTRO_TCE");
        (await ReservarAsync(_tce.Id, _gestorTce, "Asignaciones", Guid.NewGuid(), null)).Should().BeNull("el contrato no existe");
        (await ReservarAsync(_tec.Id, _adminTec, "Asignaciones", _contrato, null)).Should().BeNull("el Tenant TEC no lee por aquí");
        (await TrazasAsync()).Should().BeEmpty("ninguna de esas llamadas pasó el gate");

        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            contexto.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_tce.Id, _adminTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        (await ReservarAsync(_tce.Id, _gestorTce, "Asignaciones", _contrato, null)).Should().BeNull("C2: TEC revocó la lectura de TCE");
        (await TrazasAsync()).Should().BeEmpty();
        (await ReservarAsync(_otroTce.Id, _adminOtroTce, "Asignaciones", _deOtroTce, null)).Should().NotBeNull(
            "control positivo: la revocación es solo del par");
    }

    [Fact]
    public async Task Con_el_token_de_otro_Tenant_TCE_no_hay_testigo_aunque_la_GUC_diga_el_Tenant_TCE()
    {
        await using var contexto = Contexto(_otroTce.Id, _adminOtroTce);
        await contexto.Database.OpenConnectionAsync();
        await contexto.Database.ExecuteSqlAsync($"SELECT set_config('app.tenant_id', {_tce.Id.ToString()}, false)");
        (await EscalarAsync(contexto, "SELECT current_setting('app.tenant_id') AS \"Value\""))
            .Should().Be(_tce.Id.ToString(), "control: la GUC quedó con el Tenant TCE del contrato");

        (await ReservarAsync(contexto, "Asignaciones", _contrato, null)).Should().BeNull("el Tenant lector sale del token firmado, no de la GUC");
        (await TrazasAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task La_Apertura_solo_da_testigo_para_un_Documento_del_alcance()
    {
        // La Apertura no tiene v2 hasta la PR 4: su regla de alcance se fija con la reserva de la PR 1 en esta base.
        await ConLaReservaDeLaPr1Async();
        (await ReservarAsync(_tce.Id, _gestorTce, "Apertura", _contrato, _documentoAna))
            .Should().BeNull("C4: la asignación de Ana está por confirmar");
        (await ReservarAsync(_tce.Id, _gestorTce, "Apertura", _contrato, Guid.NewGuid())).Should().BeNull("el Documento no existe");
        (await ReservarAsync(_otroTce.Id, _adminOtroTce, "Apertura", _deOtroTce, _documentoAna))
            .Should().BeNull("Ana no está asignada al contrato de OTRO_TCE");
        (await TrazasAsync()).Should().BeEmpty("una Apertura fuera del alcance no deja traza");

        var deEmpresa = await ReservarAsync(_tce.Id, _gestorTce, "Apertura", _contrato, _documentoEmpresa);
        deEmpresa.Should().NotBeNull("los Documentos de la Empresa propia única están en el alcance");
        (await ReservaAsync(deEmpresa!.Value))!.DocumentoId.Should().Be(_documentoEmpresa);

        (await DecidirAsync(_ana, confirmar: true)).Should().Be("Confirmada");
        var deAna = await ReservarAsync(_tce.Id, _gestorTce, "Apertura", _contrato, _documentoAna);
        deAna.Should().NotBeNull("con la asignación Confirmada, el Documento de Ana entra en el alcance");
        var traza = (await ReservaAsync(deAna!.Value))!;
        (traza.Tipo, traza.DocumentoId, traza.TenantLectorId).Should().Be(("Apertura", (Guid?)_documentoAna, _tce.Id));
    }

    [Theory]
    [InlineData("Otro", false)]
    [InlineData(null, false)]
    [InlineData("Apertura", false)]
    [InlineData("Listado", true)]
    [InlineData("Asignaciones", true)]
    public async Task Un_tipo_desconocido_o_un_Documento_que_no_corresponde_responde_22023(string? tipo, bool conDocumento)
    {
        var llamada = () => ReservarAsync(_tce.Id, _gestorTce, tipo, _contrato, conDocumento ? _documentoEmpresa : null);

        (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InvalidParameterValue);
        (await TrazasAsync()).Should().BeEmpty();
    }

    // AnadeLecturaAsignacionesConTestigo: solo se reservan los tipos con una v2 que los consuma; los demás tipos conocidos
    // responden 0A000 sin pasar por el gate ni dejar fila, aunque el gate esté abierto y el Documento esté en el alcance.
    [Theory]
    [InlineData("Listado", false)]
    [InlineData("Perfiles", false)]
    [InlineData("Apertura", true)]
    public async Task Un_tipo_sin_lectura_que_lo_consuma_responde_0A000_y_no_deja_traza(string tipo, bool conDocumento)
    {
        var llamada = () => ReservarAsync(_tce.Id, _gestorTce, tipo, _contrato, conDocumento ? _documentoEmpresa : null);

        (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.FeatureNotSupported);
        (await TrazasAsync()).Should().BeEmpty();
        (await ReservarAsync(_tce.Id, _gestorTce, "Asignaciones", _contrato, null)).Should().NotBeNull("control: Asignaciones sí reserva");
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task Fuera_de_READ_COMMITTED_la_reserva_responde_25000(System.Data.IsolationLevel aislamiento)
    {
        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            await using var transaccion = await contexto.Database.BeginTransactionAsync(aislamiento);
            var llamada = () => ReservarAsync(contexto, "Asignaciones", _contrato, null);
            (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25000",
                "con la instantánea de la transacción no vería una revocación del par ya confirmada");
        }

        (await ReservarAsync(_tce.Id, _gestorTce, "Asignaciones", _contrato, null)).Should().NotBeNull("control: en READ COMMITTED sí reserva");
    }

    [Fact]
    public async Task El_Down_sin_reservas_pasa_y_con_una_reserva_falla_sin_dejar_nada_a_medias()
    {
        // La traza histórica de la v1 tiene las columnas nuevas a NULL y no cuenta como reserva.
        (await FuncionesInboundSinConsumidorDePrueba.LeerAsignacionesV1ComoPropietarioAsync(
            _cadena, _tce.Id, _gestorTce, _contrato)).Should().Be(1);
        (await TrazasAsync()).Should().ContainSingle("control: la lectura v1 dejó su traza");

        (await EjecutarDownAsync()).Should().BeNull("sin reservas el Down pasa (y se deshace con su transacción)");

        var testigo = await ReservarAsync(_tce.Id, _gestorTce, "Asignaciones", _contrato, null);
        testigo.Should().NotBeNull();
        var fallo = await EjecutarDownAsync();
        fallo.Should().NotBeNull("con una reserva el Down se niega");
        fallo!.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        fallo.MessageText.Should().Contain("hay trazas reservadas", "se niega por la reserva y no por el rol, que sí evita la RLS");

        (await ReservaAsync(testigo!.Value)).Should().NotBeNull("el rollback conserva la reserva y sus columnas");
        (await ReservarAsync(_tce.Id, _gestorTce, "Asignaciones", _contrato, null)).Should().NotBeNull("y la función");
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task El_Down_fuera_de_READ_COMMITTED_responde_25000_antes_de_mirar_las_reservas(System.Data.IsolationLevel aislamiento)
    {
        var fallo = await EjecutarDownAsync(aislamiento);

        fallo.Should().NotBeNull("con una instantánea fijada el EXISTS no vería una reserva confirmada antes del candado");
        fallo!.SqlState.Should().Be("25000");
        (await EjecutarDownAsync()).Should().BeNull("control: sin reservas y en READ COMMITTED el mismo Down pasa");
    }

    // El SQL que EF genera para el Down, en una transacción que se deshace siempre, como propietario. Devuelve el fallo, o null
    // si pasó entero (y entonces comprueba que quitó la función y las columnas).
    private async Task<PostgresException?> EjecutarDownAsync(System.Data.IsolationLevel aislamiento = System.Data.IsolationLevel.ReadCommitted)
    {
        await using var contexto = Contexto(_tec.Id);
        var comandos = contexto.GetService<IMigrationsSqlGenerator>()
            .Generate(new AnadeReservaDeLecturaInbound().DownOperations, contexto.Model);
        comandos.Should().HaveCountGreaterThanOrEqualTo(2, "control: la guarda y el borrado");
        comandos.Should().OnlyContain(c => !c.TransactionSuppressed,
            "el migrador ejecuta el Down en una sola transacción solo si ningún comando la suprime");
        await contexto.Database.OpenConnectionAsync();
        await using var transaccion = await contexto.Database.BeginTransactionAsync(aislamiento);
        try
        {
            foreach (var comando in comandos)
                await contexto.Database.ExecuteSqlRawAsync(comando.CommandText);
            (await EscalarAsync(contexto, """
                SELECT (to_regprocedure('public.app_inbound_reservar_lectura(text, uuid, uuid)') IS NULL)::text || '|' ||
                       (SELECT count(*) FROM pg_attribute
                         WHERE attrelid = 'public."AccesosLecturaInbound"'::regclass
                           AND attname IN ('XidReserva', 'ConsumidaEnUtc') AND NOT attisdropped)::text AS "Value"
                """)).Should().Be("true|0", "el Down que pasa quita la función y las dos columnas");
            return null;
        }
        catch (PostgresException fallo)
        {
            return fallo;
        }
        finally
        {
            await transaccion.RollbackAsync();
        }
    }

    private sealed record Reserva(
        Guid TenantId, string Tipo, Guid? DocumentoId, Guid ContratoAccesoId, Guid TenantLectorId, Guid? TenantOrigenLectorId,
        Guid UsuarioId, Guid? ConsentimientoId, Guid? AutorizacionId, string? XidReserva, string? EstadoXid, bool Consumida);

    // Como propietario (no sujeto a RLS): la fila del testigo, con las columnas que el modelo de EF no mapea.
    private async Task<Reserva?> ReservaAsync(Guid testigo)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            SELECT "TenantId", "Tipo", "DocumentoId", "ContratoAccesoId", "TenantLectorId", "TenantOrigenLectorId", "UsuarioId",
                   "ConsentimientoId", "AutorizacionId", "XidReserva"::text, pg_xact_status("XidReserva")::text, "ConsumidaEnUtc" IS NOT NULL
              FROM public."AccesosLecturaInbound" WHERE "Id" = @id
            """, conexion);
        comando.Parameters.AddWithValue("id", testigo);
        await using var lector = await comando.ExecuteReaderAsync();
        if (!await lector.ReadAsync())
            return null;
        Guid? Opcional(int i) => lector.IsDBNull(i) ? null : lector.GetGuid(i);
        string? Texto(int i) => lector.IsDBNull(i) ? null : lector.GetString(i);
        return new Reserva(lector.GetGuid(0), lector.GetString(1), Opcional(2), lector.GetGuid(3), lector.GetGuid(4), Opcional(5),
            lector.GetGuid(6), Opcional(7), Opcional(8), Texto(9), Texto(10), lector.GetBoolean(11));
    }

    private async Task<string> EstadoXidAsync(string xid)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("SELECT pg_xact_status(@xid::xid8)::text", conexion);
        comando.Parameters.AddWithValue("xid", xid);
        return (string)(await comando.ExecuteScalarAsync())!;
    }

    // Como propietario (no sujeto a RLS): todas las trazas, de cualquier Tenant.
    private async Task<List<Guid>> TrazasAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("""SELECT "Id" FROM public."AccesosLecturaInbound" """, conexion);
        var ids = new List<Guid>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            ids.Add(lector.GetGuid(0));
        return ids;
    }

    private async Task<Guid?> ReservarAsync(Guid tenant, Guid usuario, string? tipo, Guid contrato, Guid? documento)
    {
        await using var contexto = Contexto(tenant, usuario);
        return await ReservarAsync(contexto, tipo, contrato, documento);
    }

    // Por EF, para que la llamada pase por los interceptores del contexto firmado. El testigo sale como texto: NULL si no hay.
    private static async Task<Guid?> ReservarAsync(CaeManagerDbContext contexto, string? tipo, Guid contrato, Guid? documento)
    {
        var testigo = (await contexto.Database.SqlQueryRaw<string>(
            """SELECT public.app_inbound_reservar_lectura(@tipo, @contrato, @documento)::text AS "Value" """,
            new NpgsqlParameter("tipo", NpgsqlDbType.Text) { Value = (object?)tipo ?? DBNull.Value },
            new NpgsqlParameter("contrato", NpgsqlDbType.Uuid) { Value = contrato },
            new NpgsqlParameter("documento", NpgsqlDbType.Uuid) { Value = (object?)documento ?? DBNull.Value }).ToListAsync()).Single();
        return testigo is null ? null : Guid.Parse(testigo);
    }

    // Como propietario, solo en la base de esta prueba: la definición de la reserva de la PR 1 (los cuatro tipos), con el
    // EXECUTE del runtime que la migración de la PR 2 le da. Fija las reglas de los tipos que aún no tienen v2.
    private async Task ConLaReservaDeLaPr1Async()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            AnadeLecturaAsignacionesConTestigo.RestauraReservaDeLaPr1 +
            "\nGRANT EXECUTE ON FUNCTION public.app_inbound_reservar_lectura(text, uuid, uuid) TO cae_app_runtime;", conexion);
        await comando.ExecuteNonQueryAsync();
    }

    // sql es siempre un literal de este fichero, con la columna "Value".
    private static async Task<string> EscalarAsync(CaeManagerDbContext contexto, string sql) =>
        (await contexto.Database.SqlQueryRaw<string>(sql).ToListAsync()).Single();

    private async Task<string> DecidirAsync(Guid asignacion, bool confirmar)
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        return (await contexto.Database.SqlQueryRaw<string>(
            """SELECT public.app_inbound_tce_decidir_asignacion(@contrato, @asignacion, @confirmar, false) AS "Value" """,
            new NpgsqlParameter("contrato", _contrato),
            new NpgsqlParameter("asignacion", asignacion),
            new NpgsqlParameter("confirmar", confirmar)).ToListAsync()).Single();
    }

    private async Task<Guid> ContratoVinculadoAsync(CaeManagerDbContext contexto, string propiaNombre, string propiaCif, string centroNombre)
    {
        var propia = new Empresa(propiaNombre, propiaCif);
        var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
        contexto.Empresas.AddRange(propia, contratistaLocal);
        var centro = new Centro(propia.Id, propia.Id, centroNombre);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(propia.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
        contrato.VincularTenantContratista(_tec.Id);
        contexto.ContratosAcceso.Add(contrato);
        contexto.ProductosContratados.Add(LineaInboundVigente());
        await contexto.SaveChangesAsync();
        await PedidosDelCentroDePrueba.PedirAsync(contexto, centro.Id, PedidosDelCentroDePrueba.Formacion, PedidosDelCentroDePrueba.Seguro);
        return contrato.Id;
    }

    private async Task<Guid> CentroDelContratoAsync(Guid contrato)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("""SELECT "CentroId" FROM public."ContratosAcceso" WHERE "Id" = @id""", conexion);
        comando.Parameters.AddWithValue("id", contrato);
        return (Guid)(await comando.ExecuteScalarAsync())!;
    }

    private static ProductoContratado LineaInboundVigente() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        Pagador, TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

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

    // Sin usuario: identidad propietaria (siembra). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, Guid? tenantOrigen = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.Administrador, tenantOrigenId: tenantOrigen ?? tenantId) : null;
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
