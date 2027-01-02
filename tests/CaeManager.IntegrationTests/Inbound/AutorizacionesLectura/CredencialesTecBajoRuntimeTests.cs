using System.Globalization;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Carné del Trabajador del Tenant TEC (AF-04): <c>app_inbound_tec_credenciales()</c> bajo <c>cae_app_runtime</c> con el
/// contexto firmado. El Tenant TEC lee las credenciales de acceso que el Tenant TCE emitió a sus Trabajadores (origen el
/// Tenant TEC del contexto), una por Trabajador y Tenant TCE, con los Centros sin baja de los contratos de acceso que pasan el gate
/// D10 y en los que ese Trabajador tiene evidencia Aceptada y una asignación individual confirmada y vigente. Sin identidad de persona del Tenant TCE ni motivo de
/// revocación (P-4); un carné no disponible sale sin serie ni fecha, así que no hay con qué firmar.
/// </summary>
public class CredencialesTecBajoRuntimeTests : IAsyncLifetime
{
    private const string Funcion = "public.app_inbound_tec_credenciales()";
    private const string FuncionAsignacionesTce = "public.app_inbound_tce_asignaciones_confirmadas(uuid, uuid, uuid)";
    private const string FuncionCotejo = "public.app_inbound_tce_coteja_identidad(uuid, uuid, uuid, uuid)";
    private const string HuellaFicticia = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static readonly DateTime Antes = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Despues = new(2026, 11, 15, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _otroTec = new("Otro Tenant TEC de prueba");
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly Guid _gestorTce = Guid.NewGuid();
    private DateOnly _hoy;

    // Trabajadores de su Tenant TEC: la credencial del Tenant TCE los nombra sin FK, y la función solo devuelve credenciales
    // de un Trabajador del Tenant TEC del contexto que existe y no está eliminado ni anonimizado
    // (EndureceFuncionesDefinerInbound). Todos existen, para que cada exclusión de abajo se deba a su propia regla.
    private Guid _conCarne;
    private Guid _revocado;
    private Guid _reemitido;
    private Guid _sinEvidencia;
    private Guid _soloEnFinalizado;
    private Guid _soloSinAsignacion;
    private Guid _credencialEliminada;
    private Guid _deOtroTec;

    private Guid _centroSinFin;
    private Guid _centroConFin;
    private Guid _centroFinalizado;
    private Guid _contratoSinFin;
    private Guid _contratoConFin;
    private DateOnly _finContrato;
    private Guid _credencialConCarne;
    private Guid _credencialRevocada;
    private Guid _credencialReemitida;
    private Guid _credencialRevocadaPosterior;
    private readonly Dictionary<string, Guid> _credencialesExcluidas = [];

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tce.Id);
        await contexto.Database.MigrateAsync();
        _hoy = DiaDeNegocio.De(await contexto.Database.SqlQueryRaw<DateTime>(
            """SELECT pg_catalog.now() AS "Value" """).SingleAsync());
        contexto.Tenants.AddRange(_tce, _tec, _otroTec);

        var cliente = Empresa.CrearComoCliente("Cliente empresarial de Delta Sur", "B10380186", false, null, null);
        var contratistaLocal = new Empresa("Montajes Moncayo S.L.", "B10380194");
        contexto.Empresas.AddRange(cliente, contratistaLocal);
        var centroSinFin = new Centro(cliente.Id, cliente.Id, "Nave logística norte");
        var centroConFin = new Centro(cliente.Id, cliente.Id, "Nave logística sur");
        var centroFinalizado = new Centro(cliente.Id, cliente.Id, "Almacén cerrado");
        contexto.Centros.AddRange(centroSinFin, centroConFin, centroFinalizado);
        var formacion = new TipoDocumento("Formación específica del puesto", null, false, 0, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        contexto.TiposDocumento.Add(formacion);
        await contexto.SaveChangesAsync();
        _centroSinFin = centroSinFin.Id;
        _centroConFin = centroConFin.Id;
        _centroFinalizado = centroFinalizado.Id;
        _finContrato = _hoy.AddDays(30);

        var propios = await TrabajadoresAsync(_tec.Id, 7);
        (_conCarne, _revocado, _reemitido, _sinEvidencia, _soloEnFinalizado, _credencialEliminada) =
            (propios[0], propios[1], propios[2], propios[3], propios[4], propios[5]);
        _soloSinAsignacion = propios[6];
        _deOtroTec = (await TrabajadoresAsync(_otroTec.Id, 1))[0];

        ContratoAcceso Contrato(Guid centro, DateOnly? fin = null)
        {
            var c = ContratoAcceso.Crear(cliente.Id, centro, contratistaLocal.Id, _hoy.AddDays(-10), fin, null);
            c.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(c);
            return c;
        }

        var sinFin = Contrato(centroSinFin.Id);
        var conFin = Contrato(centroConFin.Id, _finContrato);
        var sinAsignacionEnElMismoCentro = Contrato(centroConFin.Id);
        var finalizado = Contrato(centroFinalizado.Id);
        _contratoSinFin = sinFin.Id;
        _contratoConFin = conFin.Id;
        contexto.ProductosContratados.Add(LineaInbound());
        await contexto.SaveChangesAsync();

        foreach (var contrato in new[] { sinFin, conFin, finalizado, sinAsignacionEnElMismoCentro })
            contexto.EvidenciasInbound.Add(Evidencia(contrato.Id, _tec.Id, formacion.Id, _conCarne));
        foreach (var trabajador in new[] { _revocado, _reemitido, _credencialEliminada })
            contexto.EvidenciasInbound.Add(Evidencia(sinFin.Id, _tec.Id, formacion.Id, trabajador));
        contexto.EvidenciasInbound.Add(Evidencia(finalizado.Id, _tec.Id, formacion.Id, _soloEnFinalizado));
        contexto.EvidenciasInbound.Add(Evidencia(sinFin.Id, _tec.Id, formacion.Id, _soloSinAsignacion));
        // Una evidencia de otro Tenant TEC colgada del contrato vinculado a este.
        contexto.EvidenciasInbound.Add(Evidencia(sinFin.Id, _otroTec.Id, formacion.Id, _deOtroTec));

        var conCarne = Emitir(_tec.Id, _conCarne, Antes);
        var revocada = Emitir(_tec.Id, _revocado, Antes);
        revocada.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _gestorTce, Despues);
        // La Emitida gana aunque la revocada sea posterior: el orden es primero el estado y después la fecha.
        var reemitida = Emitir(_tec.Id, _reemitido, Antes);
        var revocadaPosterior = Emitir(_tec.Id, _reemitido, Despues);
        revocadaPosterior.Revocar(MotivoRevocacionCredencial.FinDeLaRelacion, _gestorTce, Despues);
        var sinEvidencia = Emitir(_tec.Id, _sinEvidencia, Antes);
        var soloSinAsignacion = Emitir(_tec.Id, _soloSinAsignacion, Antes);
        var soloEnFinalizado = Emitir(_tec.Id, _soloEnFinalizado, Antes);
        var eliminada = Emitir(_tec.Id, _credencialEliminada, Antes);
        eliminada.MarcarComoEliminado(_gestorTce);
        var deOtroTec = Emitir(_otroTec.Id, _deOtroTec, Antes);
        contexto.CredencialesAcceso.AddRange(conCarne, revocada, reemitida, revocadaPosterior, sinEvidencia, soloSinAsignacion, soloEnFinalizado,
            eliminada, deOtroTec);
        await contexto.SaveChangesAsync();

        await using (var tec = Contexto(_tec.Id))
        {
            void Asignar(ContratoAcceso contrato, Guid trabajador) =>
                tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                    _tce.Id, contrato.Id, contrato.CentroId, trabajador, _usuarioTec, Antes));

            foreach (var trabajador in new[] { _conCarne, _revocado, _reemitido, _credencialEliminada, _sinEvidencia })
                Asignar(sinFin, trabajador);
            Asignar(conFin, _conCarne);
            Asignar(finalizado, _conCarne);
            Asignar(finalizado, _soloEnFinalizado);
            await tec.SaveChangesAsync();
        }
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id);
        // El contrato deja de admitir nuevas Asignaciones en el momento del cierre.
        finalizado.Finalizar(_hoy.AddDays(-1));
        await contexto.SaveChangesAsync();

        _credencialConCarne = conCarne.Id;
        _credencialRevocada = revocada.Id;
        _credencialReemitida = reemitida.Id;
        _credencialRevocadaPosterior = revocadaPosterior.Id;
        _credencialesExcluidas["sin evidencia del Trabajador en ningún contrato"] = sinEvidencia.Id;
        _credencialesExcluidas["con evidencia y sin asignación individual"] = soloSinAsignacion.Id;
        _credencialesExcluidas["evidencia solo en un contrato Finalizado (gate D10)"] = soloEnFinalizado.Id;
        _credencialesExcluidas["credencial eliminada"] = eliminada.Id;
        _credencialesExcluidas["credencial de otro Tenant TEC"] = deOtroTec.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    private async Task<IReadOnlyList<AsignacionIndividualConfirmada>> LeerAsignaciones(Guid tenantFirmado, Guid? centro = null, bool cotejar = false,
        bool conEmpresaDeBaja = false)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        return await LeerAsignaciones(transaccion, tenantFirmado, centro, cotejar, conEmpresaDeBaja: conEmpresaDeBaja);
    }

    private async Task<IReadOnlyList<AsignacionIndividualConfirmada>> LeerAsignaciones(
        NpgsqlTransaction transaccion, Guid tenantFirmado, Guid? centro = null, bool cotejar = false,
        bool todosLosTrabajadores = false, Guid? evidenciaParaEmitir = null, bool conEmpresaDeBaja = false)
    {
        var conexion = transaccion.Connection!;
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenantFirmado, tenantOrigenId: tenantFirmado,
            usuarioId: _gestorTce, local: true, transaccion: transaccion);
        var tenant = new TenantActualAmbiental { TenantId = tenantFirmado };
        await using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion).Options, new EphemeralDataProtectionProvider(), tenant);
        await contexto.Database.UseTransactionAsync(transaccion);
        return await ((IContratosAccesoQueryContext)contexto).ListarAsignacionesConfirmadasAsync(
            _tec.Id, centro, todosLosTrabajadores ? null : _conCarne, default, cotejar, evidenciaParaEmitir,
            conEmpresaDeBaja: conEmpresaDeBaja);
    }

    [Fact]
    public async Task El_cotejo_de_todo_el_Centro_en_solo_lectura_conserva_incluso_al_Trabajador_sin_evidencia()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var lectura = await conexion.BeginTransactionAsync();
        await using (var comando = new NpgsqlCommand("SET TRANSACTION READ ONLY", conexion, lectura))
            await comando.ExecuteNonQueryAsync();

        var filas = await LeerAsignaciones(lectura, _tce.Id, _centroSinFin, cotejar: true, todosLosTrabajadores: true);
        filas.Select(a => a.TrabajadorId).Should().BeEquivalentTo([_conCarne, _revocado, _reemitido, _credencialEliminada, _sinEvidencia]);
        filas.Should().OnlyContain(a => a.CentroId == _centroSinFin && a.ContratoAccesoId == _contratoSinFin);
        filas.Where(a => a.RequiereReemision).Select(a => a.TrabajadorId).Should().Equal([_sinEvidencia],
            "también difieren la credencial revocada y la eliminada, pero ninguna cuenta");
        filas.Single(a => !a.FaltaValidarDocumento).TrabajadorId.Should().Be(_conCarne);
    }

    [Fact]
    public async Task La_aceptacion_en_revision_no_permite_emitir_y_no_afecta_al_otro_contrato()
    {
        await using var contexto = Contexto(_tce.Id);
        var propia = await contexto.EvidenciasInbound.SingleAsync(e =>
            e.ContratoAccesoId == _contratoSinFin && e.TrabajadorOrigenId == _conCarne);
        await contexto.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public."ColaRevisionIdentidad"
                ("TenantId","ClienteEmpresarialId","TenantOrigenId","TrabajadorOrigenId","EvidenciaId","Generacion","VersionEvidencia")
            SELECT c."TenantId",c."ClienteEmpresarialId",{_tec.Id},{_conCarne},{propia.Id},1,{propia.Version}
              FROM public."ContratosAcceso" c WHERE c."Id"={_contratoSinFin}
            """);
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var escritura = await conexion.BeginTransactionAsync();
        (await LeerAsignaciones(escritura, _tce.Id, evidenciaParaEmitir: propia.Id)).Should().BeEmpty();
        (await LeerAsignaciones(_tce.Id, _centroConFin, cotejar: true)).Single().FaltaValidarDocumento.Should().BeFalse();
    }

    [Fact]
    public async Task Al_emitir_solo_se_devuelve_la_asignacion_de_la_evidencia_indicada()
    {
        await using var contexto = Contexto(_tce.Id);
        var evidencias = await contexto.EvidenciasInbound.Where(e => e.ContratoAccesoId == _contratoSinFin).ToListAsync();
        var propia = evidencias.Single(e => e.TrabajadorOrigenId == _conCarne).Id;
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var escritura = await conexion.BeginTransactionAsync();

        (await LeerAsignaciones(escritura, _tce.Id, evidenciaParaEmitir: propia)).Should()
            .Equal([new AsignacionIndividualConfirmada(_conCarne, _contratoSinFin, _centroSinFin)]);
        (await LeerAsignaciones(escritura, _tce.Id, _centroConFin, evidenciaParaEmitir: propia)).Should().BeEmpty();
        foreach (var id in evidencias.Where(e => e.Id != propia).Select(e => e.Id).Append(Guid.NewGuid()))
            (await LeerAsignaciones(escritura, _tce.Id, evidenciaParaEmitir: id)).Should().BeEmpty();
    }

    // Altera el escenario con el rol de migraciones (sin RLS), como ConfirmacionAsignacionesDePrueba: la lectura bajo runtime
    // es lo que se prueba, no cómo se llega a cada estado.
    private async Task AlterarComoPropietarioAsync(string sql, Guid contrato)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        comando.Parameters.AddWithValue("contrato", contrato);
        comando.Parameters.AddWithValue("tce", _tce.Id);
        await comando.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task La_lectura_TCE_no_da_la_asignacion_sin_participacion_vigente_ni_linea_Inbound()
    {
        var asignacionSinFin = new AsignacionIndividualConfirmada(_conCarne, _contratoSinFin, _centroSinFin);
        var asignacionConFin = new AsignacionIndividualConfirmada(_conCarne, _contratoConFin, _centroConFin);
        async Task<bool> HayCotejoAsync(Guid centro)
        {
            await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
            await conexion.OpenAsync();
            await using var transaccion = await conexion.BeginTransactionAsync();
            await ContextoRlsDePruebas.FijarAsync(conexion, _tce.Id, _tce.Id, _gestorTce, local: true, transaccion: transaccion);
            await using var comando = new NpgsqlCommand(
                "SELECT * FROM public.app_inbound_tce_coteja_identidad(@tec, @centro, @trabajador, NULL)", conexion, transaccion);
            comando.Parameters.AddWithValue("tec", _tec.Id);
            comando.Parameters.AddWithValue("centro", centro);
            comando.Parameters.AddWithValue("trabajador", _conCarne);
            await using var lector = await comando.ExecuteReaderAsync();
            lector.FieldCount.Should().Be(5);
            Enumerable.Range(0, lector.FieldCount).Select(lector.GetFieldType).Should()
                .Equal(typeof(Guid), typeof(Guid), typeof(Guid), typeof(bool), typeof(bool));
            return await lector.ReadAsync();
        }

        (await HayCotejoAsync(_centroSinFin)).Should().BeTrue();
        (await LeerAsignaciones(_tce.Id)).Should().BeEquivalentTo([asignacionSinFin, asignacionConFin]);

        // Sin participación vigente del Tenant TEC (aquí, eliminada; el trigger de salida irreversible no deja volver de
        // Retirada o Anulada a Activa, y el caso tiene que poder restaurarse).
        await AlterarComoPropietarioAsync(
            """UPDATE public."ParticipacionesContratoAcceso" SET "EstaEliminado" = true WHERE "ContratoAccesoId" = @contrato""",
            _contratoSinFin);
        (await LeerAsignaciones(_tce.Id)).Should().Equal([asignacionConFin],
            "una asignación Confirmada no basta si el Tenant TEC ya no participa en el contrato de acceso");
        (await HayCotejoAsync(_centroSinFin)).Should().BeFalse();
        (await HayCotejoAsync(Guid.NewGuid())).Should().BeFalse();

        await AlterarComoPropietarioAsync(
            """UPDATE public."ParticipacionesContratoAcceso" SET "EstaEliminado" = false WHERE "ContratoAccesoId" = @contrato""",
            _contratoSinFin);
        (await LeerAsignaciones(_tce.Id)).Should().BeEquivalentTo([asignacionSinFin, asignacionConFin],
            "restaurar la participación devuelve la asignación");

        await AlterarComoPropietarioAsync(
            """UPDATE public."ProductosContratados" SET "EstaEliminado" = true WHERE "TenantId" = @tce AND "Linea" = 'Inbound'""",
            _contratoSinFin);
        (await LeerAsignaciones(_tce.Id)).Should().BeEmpty("sin la línea Inbound vigente del Tenant TCE no se lee nada, sin error");
        (await HayCotejoAsync(_centroSinFin)).Should().BeFalse();
    }

    // Sustituye al test de la #391 que fijaba que la lectura del Tenant TCE daba el contrato Finalizado hasta su cierre real,
    // inclusive. AlineaCierreRealLecturasInboundConAptitud alinea las dos lecturas con la aptitud, la portería y la emisión de
    // la credencial, que solo cuentan un contrato Activo: el día del cierre real ninguna superficie da acceso, y finalizar
    // un contrato lo pasa a Finalizado en el momento, aunque su cierre real sea hoy o futuro.
    [Theory]
    [InlineData(1)]   // antes del cierre real
    [InlineData(0)]   // el día del cierre real
    [InlineData(-1)]  // después del cierre real
    public async Task Al_finalizar_el_contrato_ni_la_lectura_TCE_ni_el_carne_lo_dan_sea_cual_sea_el_dia_del_cierre(int diasHastaCierre)
    {
        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await runtime.OpenAsync();
        await using var lectura = await runtime.BeginTransactionAsync();
        var hoy = await DiaDeLecturaAsync(lectura);
        var asignacionSinFin = new AsignacionIndividualConfirmada(_conCarne, _contratoSinFin, _centroSinFin);
        var asignacionConFin = new AsignacionIndividualConfirmada(_conCarne, _contratoConFin, _centroConFin);
        (await LeerAsignaciones(lectura, _tce.Id)).Should().BeEquivalentTo([asignacionSinFin, asignacionConFin], "control de partida");
        (await CentrosDelCarneAsync(lectura)).Should().BeEquivalentTo([_centroSinFin, _centroConFin], "control de partida");

        await using (var tce = Contexto(_tce.Id))
        {
            (await tce.ContratosAcceso.SingleAsync(c => c.Id == _contratoConFin)).Finalizar(hoy.AddDays(diasHastaCierre));
            await tce.SaveChangesAsync();
        }

        (await LeerAsignaciones(lectura, _tce.Id)).Should().Equal([asignacionSinFin],
            "la aptitud no cuenta un contrato Finalizado, tampoco el día de su cierre real ni antes");
        (await CentrosDelCarneAsync(lectura)).Should().Equal([_centroSinFin],
            "el Centro cuyo único contrato con asignación se finaliza sale del carné el mismo día en las dos lecturas");
    }

    // Las dos funciones usan now(), constante en la transacción incluso si se cruza la medianoche de Madrid.
    // En READ COMMITTED cada lectura ve los cambios ya confirmados desde la conexión de siembra.
    private static async Task<DateOnly> DiaDeLecturaAsync(NpgsqlTransaction lectura)
    {
        await using var comando = new NpgsqlCommand("SELECT pg_catalog.now()", lectura.Connection, lectura);
        return DiaDeNegocio.De((DateTime)(await comando.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData(Funcion)]
    [InlineData(FuncionAsignacionesTce)]
    public async Task El_dia_del_cierre_cambia_a_medianoche_de_Madrid_aunque_en_UTC_siga_siendo_ayer(string firma)
    {
        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await runtime.OpenAsync();
        await using var lectura = await runtime.BeginTransactionAsync();
        var funcion = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(runtime, lectura, firma));

        // Evaluamos la expresión instalada de v_hoy sustituyendo solo el reloj, sin redefinir la función.
        var asignacion = funcion.Definicion.Split('\n').Select(l => l.Trim())
            .Single(l => l.StartsWith("v_hoy ", StringComparison.Ordinal) && l.Contains(":="));
        var expresion = asignacion.Split(":=")[1].Trim().TrimEnd(';');
        expresion.Should().Contain("pg_catalog.now()");
        await using var comando = new NpgsqlCommand(
            "SELECT " + expresion.Replace("pg_catalog.now()", "@instante"), runtime, lectura);
        var medianoche = DiaDeNegocio.InicioEnUtc(_hoy);
        DateOnly.FromDateTime(medianoche).Should().Be(_hoy.AddDays(-1));
        foreach (var instante in new[] { medianoche.AddSeconds(-1), medianoche })
        {
            comando.Parameters.Clear();
            comando.Parameters.AddWithValue("instante", instante);
            await using var lector = await comando.ExecuteReaderAsync();
            (await lector.ReadAsync()).Should().BeTrue();
            lector.GetFieldValue<DateOnly>(0).Should().Be(DiaDeNegocio.De(instante),
                $"{firma} debe cambiar de día al empezar el día de negocio");
        }
    }

    // Un contrato Activo con cierre real solo lo deja el relevo azul/verde (la versión anterior de Cerrar no conoce el
    // Estado). La aptitud lo cuenta hasta su cierre real, inclusive (ContratoAcceso.EstaVigenteEn), y las dos lecturas también;
    // el fin de acceso del carné es, por contrato, el menor entre el fin contratado y el cierre real.
    [Theory]
    [InlineData(1)]   // antes del cierre real
    [InlineData(0)]   // el día del cierre real
    [InlineData(-1)]  // después del cierre real
    [InlineData(40)]  // cierre real posterior al fin contratado: manda el fin contratado
    public async Task Un_Activo_con_cierre_real_da_acceso_hasta_ese_dia_inclusive_en_las_dos_lecturas(int diasHastaCierre)
    {
        await using var runtime = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await runtime.OpenAsync();
        await using var lectura = await runtime.BeginTransactionAsync();
        var cierre = (await DiaDeLecturaAsync(lectura)).AddDays(diasHastaCierre);
        foreach (var contrato in new[] { _contratoSinFin, _contratoConFin })
        {
            await AlterarComoPropietarioAsync(
                $"""UPDATE public."ContratosAcceso" SET "FechaCierreReal" = DATE '{cierre:yyyy-MM-dd}' WHERE "Id" = @contrato AND "Estado" = 'Activo'""",
                contrato);
        }

        var asignaciones = await LeerAsignaciones(lectura, _tce.Id);
        var carne = (await LeerComoRuntimeAsync(lectura, _tec.Id, _usuarioTec)).Where(f => f.CredencialId == _credencialConCarne).ToList();
        if (diasHastaCierre < 0)
        {
            asignaciones.Should().BeEmpty("pasado el cierre real el contrato no da acceso");
            carne.Should().BeEmpty("pasado el cierre real ningún Centro sale en el carné");
            return;
        }

        asignaciones.Should().BeEquivalentTo([
            new AsignacionIndividualConfirmada(_conCarne, _contratoSinFin, _centroSinFin),
            new AsignacionIndividualConfirmada(_conCarne, _contratoConFin, _centroConFin)]);
        carne.Select(f => f.CentroId).Should().BeEquivalentTo([_centroSinFin, _centroConFin]);
        carne.Single(f => f.CentroId == _centroSinFin).VigenteHasta.Should().Be(cierre,
            "sin fin contratado, el último día de acceso es el cierre real");
        carne.Single(f => f.CentroId == _centroConFin).VigenteHasta.Should().Be(cierre < _finContrato ? cierre : _finContrato,
            "el menor entre el fin contratado y el cierre real, antes de agregar por Centro");
    }

    private async Task<List<Guid>> CentrosDelCarneAsync(NpgsqlTransaction transaccion) =>
        (await LeerComoRuntimeAsync(transaccion, _tec.Id, _usuarioTec)).Where(f => f.CredencialId == _credencialConCarne)
            .Select(f => f.CentroId).ToList();

    [Fact]
    public async Task La_lectura_TCE_y_el_QR_pierden_el_mismo_contrato_al_retirar_la_asignacion_individual()
    {
        var asignacionSinFin = new AsignacionIndividualConfirmada(_conCarne, _contratoSinFin, _centroSinFin);
        var asignacionConFin = new AsignacionIndividualConfirmada(_conCarne, _contratoConFin, _centroConFin);
        (await LeerAsignaciones(_tce.Id)).Should().BeEquivalentTo([asignacionSinFin, asignacionConFin]);
        (await LeerAsignaciones(_tce.Id, _centroConFin)).Should().Equal(asignacionConFin);
        (await LeerAsignaciones(_otroTec.Id)).Should().BeEmpty("el Tenant TCE lo decide el contexto firmado");
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Single(f => f.TrabajadorOrigenId == _conCarne && f.CentroId == _centroConFin)
            .VigenteHasta.Should().Be(_finContrato, "la evidencia en otro contrato sin fecha fin del mismo Centro no amplía el QR");

        await using (var tec = Contexto(_tec.Id))
        {
            var asignacion = await tec.AsignacionesTrabajadorContratoAcceso
                .SingleAsync(a => a.TrabajadorId == _conCarne && a.ContratoAccesoId == _contratoConFin);
            asignacion.Retirar(_usuarioTec, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }

        (await LeerAsignaciones(_tce.Id)).Should().Equal(asignacionSinFin);
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        filas.Where(f => f.TrabajadorOrigenId == _conCarne).Should().ContainSingle()
            .Which.CentroId.Should().Be(_centroSinFin);
    }

    [Fact]
    public async Task El_carne_disponible_da_serie_y_los_Centros_de_los_contratos_que_pasan_el_gate()
    {
        var filas = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Where(f => f.CredencialId == _credencialConCarne).ToList();

        filas.Select(f => f.CentroId).Should().BeEquivalentTo(new[] { _centroSinFin, _centroConFin },
            "el contrato Finalizado no pasa el gate D10 aunque el Trabajador tenga evidencia en él");
        filas.Should().OnlyContain(f => f.TenantTceId == _tce.Id && f.TenantTceNombre == _tce.Nombre
                                        && f.TrabajadorOrigenId == _conCarne && f.Disponible && f.Serie == 1);
        filas.Single(f => f.CentroId == _centroSinFin).VigenteHasta.Should().BeNull("el contrato no tiene fecha de fin");
        filas.Single(f => f.CentroId == _centroConFin).VigenteHasta.Should().Be(_finContrato);
        filas.Should().OnlyContain(f => f.FechaDatosUtc > DateTime.UtcNow.AddMinutes(-5), "es el instante de la lectura");
        (await CentroDelContratoFinalizadoExisteAsync()).Should().BeTrue("control: el Centro del contrato Finalizado existe");
    }

    [Fact]
    public async Task Una_evidencia_rechazada_no_acredita_en_el_segundo_Centro_aunque_la_credencial_sea_compartida()
    {
        await using var contexto = Contexto(_tce.Id);
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.ContratoAccesoId == _contratoConFin
            && e.TrabajadorOrigenId == _conCarne);
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _gestorTce, Despues);
        await contexto.SaveChangesAsync();

        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Where(f => f.CredencialId == _credencialConCarne)
            .Should().ContainSingle().Which.CentroId.Should().Be(_centroSinFin);
    }

    [Theory]
    [InlineData("00000020C", "0.000.020-c")]
    [InlineData("X1234567L", "x-1234567-l")]
    [InlineData("AB123456", "ab-123456")]
    [InlineData("12345678Z", "12345678\u00a0Z")]
    [InlineData("12345678Z", "12345678\u2007Z")]
    [InlineData("12345678Z", "12345678\u202fZ")]
    public async Task Corregir_el_nombre_conserva_el_carne_y_cambiar_el_documento_exige_reemitir_en_ambos_Centros(
        string documento, string enCredencial)
    {
        async Task<List<Fila>> CompartidaAsync() =>
            (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Where(f => f.CredencialId == _credencialConCarne).ToList();

        await using var contexto = Contexto(_tec.Id);
        var trabajador = await contexto.Trabajadores.SingleAsync(t => t.Id == _conCarne);
        trabajador.Actualizar("María", "Pérez", null, null, null, null);
        await contexto.SaveChangesAsync();
        (await CompartidaAsync()).Should().HaveCount(2).And.OnlyContain(f => f.Disponible && f.Serie == 1);
        (await LeerAsignaciones(_tce.Id, _centroConFin, cotejar: true)).Single().RequiereReemision.Should().BeFalse();

        trabajador.CorregirDocumentoIdentidad(documento);
        await contexto.SaveChangesAsync();
        (await CompartidaAsync()).Should().HaveCount(2).And.OnlyContain(f => !f.Disponible && f.Serie == null && f.VigenteHasta == null);
        (await LeerAsignaciones(_tce.Id, _centroConFin, cotejar: true)).Single().RequiereReemision.Should().BeTrue();
        (await LeerAsignaciones(_tce.Id, _centroSinFin, cotejar: true)).Single().RequiereReemision.Should().BeTrue();
        (await LeerAsignaciones(_tce.Id)).Should().HaveCount(2, "la regeneración sigue viendo los dos contratos");

        await using var destino = Contexto(_tce.Id);
        var credencial = await destino.CredencialesAcceso.SingleAsync(c => c.Id == _credencialConCarne);
        credencial.Regenerar("María Pérez", enCredencial, _gestorTce, Despues);
        await destino.SaveChangesAsync();
        (await CompartidaAsync()).Should().HaveCount(2).And.OnlyContain(f => f.Disponible && f.Serie == 2);
        (await LeerAsignaciones(_tce.Id, cotejar: true)).Should().HaveCount(2).And.OnlyContain(a => !a.RequiereReemision);
    }

    [Fact]
    public async Task Recuperar_el_numero_anterior_no_reactiva_el_carne_emitido()
    {
        await using var contexto = Contexto(_tec.Id);
        var trabajador = await contexto.Trabajadores.SingleAsync(t => t.Id == _conCarne);
        var original = trabajador.Dni!;
        trabajador.CorregirDocumentoIdentidad("X1234567L");
        await contexto.SaveChangesAsync();
        trabajador.CorregirDocumentoIdentidad(original);
        await contexto.SaveChangesAsync();

        (await LeerAsignaciones(_tce.Id, cotejar: true)).Should().HaveCount(2).And.OnlyContain(a => a.RequiereReemision);
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Should().NotContain(f => f.CredencialId == _credencialConCarne && f.Disponible);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(null, true)]
    public async Task El_ultimo_dia_de_la_relacion_laboral_todavia_permite_el_acceso(int? dias, bool vigente)
    {
        await using var contexto = Contexto(_tec.Id);
        var trabajador = await contexto.Trabajadores.SingleAsync(t => t.Id == _conCarne);
        trabajador.ActualizarFicha(null, null, null, null, null, null,
            dias is { } d ? _hoy.AddDays(d) : null, null, null, null, null);
        await contexto.SaveChangesAsync();

        (await LeerAsignaciones(_tce.Id)).Should().HaveCount(vigente ? 2 : 0);
        (await LeerAsignaciones(_tce.Id, cotejar: true)).Should().HaveCount(vigente ? 2 : 0);
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Any(f => f.CredencialId == _credencialConCarne && f.Disponible)
            .Should().Be(vigente);
    }

    [Fact]
    public async Task Con_contratos_vigentes_la_baja_solo_retira_del_carne_el_Centro_afectado()
    {
        var antes = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        antes.Where(f => f.CredencialId == _credencialConCarne).Select(f => f.CentroId)
            .Should().BeEquivalentTo([_centroSinFin, _centroConFin]);
        antes.Single(f => f.CredencialId == _credencialReemitida).CentroId.Should().Be(_centroSinFin);

        await DarDeBajaCentroSinFinAsync();

        var despues = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        despues.Should().NotContain(f => f.CentroId == _centroSinFin);
        despues.Should().NotContain(f => f.CredencialId == _credencialReemitida, "era su único Centro");
        var vigente = despues.Should().ContainSingle().Which;
        vigente.Should().Be(antes.Single(f => f.CentroId == _centroConFin) with { FechaDatosUtc = vigente.FechaDatosUtc });
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty();
    }

    private async Task DarDeBajaCentroSinFinAsync()
    {
        await using var contexto = Contexto(_tce.Id);
        (await contexto.Centros.SingleAsync(c => c.Id == _centroSinFin)).MarcarComoEliminado(_gestorTce);
        await contexto.SaveChangesAsync();
        (await contexto.ContratosAcceso.AsNoTracking().Where(c => c.Id == _contratoSinFin && c.Estado == EstadoContratoAcceso.Activo)
            .AnyAsync(ContratoAcceso.EstaVigenteEn(_hoy))).Should().BeTrue("solo se dio de baja el Centro");
    }

    /// <summary>
    /// La Empresa de alta no habilita a los Trabajadores de otro Tenant TEC del mismo contrato.
    /// </summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task El_lote_separa_dos_Tenants_TEC_del_mismo_contrato_al_dar_de_baja_una_Empresa(int dia)
    {
        Guid segundaEmpresa;
        await using (var tce = Contexto(_tce.Id))
        {
            var empresa = Empresa.CrearComoContraparte("Segunda Empresa del contrato", "B10380202");
            segundaEmpresa = empresa.Id;
            tce.Empresas.Add(empresa);
            await tce.SaveChangesAsync();
            var contrato = await tce.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoSinFin);
            var segunda = contrato.AnadirParticipacion(segundaEmpresa, contrato.FechaInicio);
            await tce.SaveChangesAsync();

            // IN-44, como en LecturaInboundBajoRuntimeTests. Todavía no hay comando para este segundo vínculo.
            // Solo en la base desechable de esta prueba y con el disparador restaurado antes de confirmar.
            await using var siembra = await tce.Database.BeginTransactionAsync();
            await tce.Database.ExecuteSqlRawAsync(
                """ALTER TABLE public."ParticipacionesContratoAcceso" DISABLE TRIGGER "TR_ParticipacionesContratoAcceso_TenantContratista" """);
            (await tce.Database.ExecuteSqlAsync($"""
                UPDATE public."ParticipacionesContratoAcceso" SET "TenantContratistaId" = {_otroTec.Id}
                 WHERE "Id" = {segunda.Id} AND "ContratoAccesoId" = {_contratoSinFin} AND "TenantId" = {_tce.Id}
                   AND "TenantContratistaId" IS NULL
                """)).Should().Be(1);
            await tce.Database.ExecuteSqlRawAsync(
                """ALTER TABLE public."ParticipacionesContratoAcceso" ENABLE TRIGGER "TR_ParticipacionesContratoAcceso_TenantContratista" """);
            await siembra.CommitAsync();
        }
        await using (var tec = Contexto(_otroTec.Id))
        {
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, _contratoSinFin, _centroSinFin, _deOtroTec, _usuarioOtroTec, Antes));
            await tec.SaveChangesAsync();
        }
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _otroTec.Id)).Should().Be(1);

        var primero = new FiltroAsignacionesConfirmadas(_tec.Id, _centroSinFin, null, [_contratoSinFin]);
        var segundo = primero with { TenantTecId = _otroTec.Id };
        async Task<(Guid? Tec, Guid Trabajador)[]> LeerAsync(bool cotejar = false, bool cupo = false,
            IReadOnlyList<FiltroAsignacionesConfirmadas>? filtros = null)
        {
            await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
            await conexion.OpenAsync();
            await using var transaccion = await conexion.BeginTransactionAsync();
            await ContextoRlsDePruebas.FijarAsync(conexion, _tce.Id, _tce.Id, _gestorTce, local: true, transaccion: transaccion);
            await using var db = new CaeManagerDbContext(
                new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion).Options,
                new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = _tce.Id });
            await db.Database.UseTransactionAsync(transaccion);
            var filas = await ((IContratosAccesoQueryContext)db).ListarConfirmadasPorLoteAsync(
                filtros ?? [segundo, primero], CancellationToken.None, cotejar, cupo);
            filas.Should().OnlyContain(a => a.ContratoAccesoId == _contratoSinFin && a.CentroId == _centroSinFin);
            return filas.Select(a => (a.TenantTecDelLote, a.TrabajadorId)).ToArray();
        }

        var propios = new[] { _conCarne, _revocado, _reemitido, _credencialEliminada, _sinEvidencia }
            .Select(id => (Tec: (Guid?)_tec.Id, Trabajador: id)).ToArray();
        var todos = propios.Append(((Guid?)_otroTec.Id, _deOtroTec)).ToArray();
        (await LeerAsync()).Should().BeEquivalentTo(todos);
        (await LeerAsync(cotejar: true)).Should().BeEquivalentTo(todos);

        // El mismo contrato y Centro en las dos filas. Si se agrupan los identificadores
        // de Trabajador sin su Tenant TEC, la consulta devuelve también a _conCarne.
        FiltroAsignacionesConfirmadas[] cruzados =
        [
            segundo with { TrabajadorId = _conCarne },
            primero with { TrabajadorId = _revocado }
        ];
        var esperado = ((Guid?)_tec.Id, _revocado);
        (await LeerAsync(filtros: cruzados)).Should().ContainSingle().Which.Should().Be(esperado);
        (await LeerAsync(cotejar: true, filtros: cruzados)).Should().ContainSingle().Which.Should().Be(esperado);
        (await LeerAsync(cupo: true, filtros: cruzados)).Should().ContainSingle().Which.Should().Be(esperado);

        // La baja de hoy debe cortar el acceso por la pareja (Tenant TEC, contrato)
        // sin esperar al filtro de días anteriores de la función de la empleadora.
        await DarDeBajaEmpresaAsync(segundaEmpresa, dia, horaDeMadrid: "00:00");

        (await LeerAsync()).Should().BeEquivalentTo(propios);
        (await LeerAsync(cotejar: true)).Should().BeEquivalentTo(propios);
        (await LeerAsync(cupo: true)).Should().BeEquivalentTo(todos, "la baja corta el acceso, pero conserva el cupo de cada origen");
    }

    /// <summary>
    /// Dar de baja la Empresa contratista en el Tenant TCE corta el acceso de inmediato, sin tocar el contrato.
    /// Restaurarla lo devuelve.
    /// </summary>
    [Theory]
    [InlineData(0, "00:30")]
    [InlineData(-1, "23:30")]
    public async Task La_baja_de_la_Empresa_contratista_corta_el_acceso_de_inmediato(int dia, string hora)
    {
        (await LeerAsignaciones(_tce.Id)).Should().HaveCount(2, "control de partida");
        var contratista = await ContratistaAsync();
        await DarDeBajaEmpresaAsync(contratista, dia, hora);

        (await LeerAsignaciones(_tce.Id)).Should().BeEmpty();
        (await LeerAsignaciones(_tce.Id, cotejar: true)).Should().BeEmpty();
        (await LeerAsignaciones(_tce.Id, conEmpresaDeBaja: true)).Should().HaveCount(2, "siguen ocupando cupo");

        await using (var tce = Contexto(_tce.Id))
        {
            (await tce.ContratosAcceso.SingleAsync(c => c.Id == _contratoSinFin)).Estado.Should().Be(EstadoContratoAcceso.Activo);
            (await tce.Empresas.IgnoreQueryFilters().SingleAsync(e => e.Id == contratista)).Restaurar();
            await tce.SaveChangesAsync();
        }
        (await LeerAsignaciones(_tce.Id)).Should().HaveCount(2, "restaurarla devuelve el acceso");
    }

    /// <summary>
    /// Otra Empresa del mismo contrato no arrastra a la contratista: ni la que ella subcontrata, ni la que entró por su cuenta. La
    /// que la subcontrata a ella, sí.
    /// </summary>
    [Theory]
    [InlineData("subcontratada por ella", 2)]
    [InlineData("independiente", 2)]
    [InlineData("la que la subcontrata", 1)]
    [InlineData("dos niveles por encima", 1)]
    public async Task La_baja_de_otra_Empresa_del_contrato_solo_cuenta_si_esta_por_encima(string relacion, int esperadas)
    {
        Guid otra;
        await using (var tce = Contexto(_tce.Id))
        {
            var empresa = Empresa.CrearComoContraparte("Otra Empresa del contrato", "B10380202");
            tce.Empresas.Add(empresa);
            await tce.SaveChangesAsync();
            otra = empresa.Id;
            var contrato = await tce.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoSinFin);
            var primera = contrato.Participaciones.Single();
            var nueva = contrato.AnadirParticipacion(otra, contrato.FechaInicio,
                participacionPadreId: relacion == "subcontratada por ella" ? primera.Id : null);
            await tce.SaveChangesAsync();
            var directa = nueva;
            if (relacion == "dos niveles por encima")
            {
                var intermedia = Empresa.CrearComoContraparte("Empresa intermedia del contrato", "B12345674");
                tce.Empresas.Add(intermedia);
                await tce.SaveChangesAsync();
                directa = contrato.AnadirParticipacion(intermedia.Id, contrato.FechaInicio, participacionPadreId: nueva.Id);
                await tce.SaveChangesAsync();
            }
            if (relacion is "la que la subcontrata" or "dos niveles por encima")
            {
                // La contratista sale y vuelve a entrar a través de la otra: el padre de una participación no se cambia.
                var ahora = DateTime.UtcNow;
                contrato.RetirarParticipacion(primera.EmpresaContratistaId, _hoy.AddDays(-1), _gestorTce, ahora);
                await tce.SaveChangesAsync();
                contrato.AnadirParticipacion(primera.EmpresaContratistaId, _hoy, TratamientoRequisitosReingreso.Conservar, _gestorTce, ahora, directa.Id);
                await tce.SaveChangesAsync();
            }
        }
        (await LeerAsignaciones(_tce.Id)).Should().HaveCount(2, "control de partida");

        await DarDeBajaEmpresaAsync(otra);

        (await LeerAsignaciones(_tce.Id)).Should().HaveCount(esperadas, "el otro contrato no la tiene");
    }

    /// <summary>
    /// El carné se emitió antes de la baja. Desde la baja ya no autoriza una entrada, y
    /// quien seguía dentro puede salir. Si la Empresa se restaura, el mismo carné vuelve a dar acceso.
    /// </summary>
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(-1, false, false)]
    [InlineData(-1, true, true)]
    public async Task Con_la_Empresa_dada_de_baja_se_registra_la_salida_de_quien_seguia_dentro(int dia, bool restaurada, bool daAcceso) =>
        await SalirConElCarneAnteriorAsync(async () =>
        {
            var contratista = await ContratistaAsync();
            await DarDeBajaEmpresaAsync(contratista, dia);
            if (!restaurada)
                return;
            await using var tce = Contexto(_tce.Id);
            (await tce.Empresas.IgnoreQueryFilters().SingleAsync(e => e.Id == contratista)).Restaurar();
            await tce.SaveChangesAsync();
        }, carneRetirado: false, centroDeBaja: false, daAcceso);

    [Fact]
    public async Task Antes_de_la_baja_se_leen_los_contratos_de_la_Empresa_con_el_rol_de_la_aplicacion()
    {
        var contratista = await ContratistaAsync();
        Guid subcontratada;
        await using (var tce = Contexto(_tce.Id))
        {
            var empresa = Empresa.CrearComoContraparte("Otra Empresa del contrato", "B10380202");
            tce.Empresas.Add(empresa);
            await tce.SaveChangesAsync();
            subcontratada = empresa.Id;
            var contrato = await tce.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoSinFin);
            contrato.AnadirParticipacion(subcontratada, contrato.FechaInicio, participacionPadreId: contrato.Participaciones.Single().Id);
            await tce.SaveChangesAsync();
        }

        async Task<ContratosDeAccesoDeEmpresas> LeerAsync(Guid tenant, Guid empresa)
        {
            await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
            await conexion.OpenAsync();
            await using var transaccion = await conexion.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: _gestorTce, local: true,
                transaccion: transaccion);
            await using var contexto = new CaeManagerDbContext(new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion).Options,
                new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = tenant });
            await contexto.Database.UseTransactionAsync(transaccion);
            return await new ContratosDeAccesoDeEmpresaInbound(contexto, contexto, new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite())
                .ListarSinTerminarAsync([empresa]);
        }

        var deLaContratista = await LeerAsync(_tce.Id, contratista);
        deLaContratista.Visibles.Should().HaveCount(3, "el finalizado no sale").And.OnlyContain(c => !c.SoloComoSubcontratada);
        deLaContratista.HayOcultos.Should().BeFalse();
        var deLaSubcontratada = (await LeerAsync(_tce.Id, subcontratada)).Visibles.Should().ContainSingle().Which;
        (deLaSubcontratada.Id, deLaSubcontratada.Centro, deLaSubcontratada.SoloComoSubcontratada)
            .Should().Be((_contratoSinFin, "Nave logística norte", true));
        (await LeerAsync(_otroTec.Id, contratista)).Should().BeEquivalentTo(new ContratosDeAccesoDeEmpresas([], false), "es de otro Tenant");
    }

    private async Task<Guid> ContratistaAsync()
    {
        await using var tce = Contexto(_tce.Id);
        return (await tce.ContratosAcceso.SingleAsync(c => c.Id == _contratoSinFin)).EmpresaContratistaId;
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    public async Task La_baja_por_CIF_sin_Participacion_local_corta_la_entrada_desde_el_dia_siguiente_en_Madrid(
        int diaDeBaja, bool conservaEntrada)
    {
        const string cif = "B10380202";
        await using (var tec = Contexto(_tec.Id))
        {
            (await tec.Database.ExecuteSqlAsync($"""
                UPDATE public."Empresas" SET "Cif" = {cif}
                 WHERE "TenantId" = {_tec.Id} AND "Id" = (
                     SELECT COALESCE("EmpresaId", "SubcontrataId") FROM public."Trabajadores"
                     WHERE "TenantId" = {_tec.Id} AND "Id" = {_conCarne})
                """)).Should().Be(1);
        }
        var empleadora = Empresa.CrearComoContraparte("Empresa sin Participación", cif);
        await using (var tce = Contexto(_tce.Id))
        {
            tce.Empresas.Add(empleadora);
            await tce.SaveChangesAsync();
            (await tce.ContratosAcceso.Where(ContratoVinculadoSinFinalizar.QueDependenDeLasEmpresas(
                [empleadora.Id], _hoy)).AnyAsync()).Should().BeFalse("no hay una Participación que permita nombrar el contrato");
        }

        (await LeerAsignaciones(_tce.Id, _centroSinFin)).Should().ContainSingle();
        await DarDeBajaEmpresaAsync(empleadora.Id, diaDeBaja, "00:00");
        (await LeerAsignaciones(_tce.Id, _centroSinFin)).Any().Should().Be(conservaEntrada);
    }

    private async Task DarDeBajaEmpresaAsync(Guid empresaId, int dia = -1, string horaDeMadrid = "12:00")
    {
        await using var tce = Contexto(_tce.Id);
        (await tce.Empresas.SingleAsync(e => e.Id == empresaId)).MarcarComoEliminado(_gestorTce);
        await tce.SaveChangesAsync();
        var enMadrid = _hoy.AddDays(dia).ToDateTime(TimeOnly.Parse(horaDeMadrid, CultureInfo.InvariantCulture));
        var momento = TimeZoneInfo.ConvertTimeToUtc(enMadrid, TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"));
        (await tce.Database.ExecuteSqlAsync(
            $"""UPDATE public."Empresas" SET "EliminadoEnUtc" = {momento} WHERE "Id" = {empresaId}""")).Should().Be(1);
    }

    [Fact]
    public async Task El_QR_anterior_permite_cerrar_la_entrada_aunque_el_carne_ya_no_se_ofrezca() =>
        await SalirConElCarneAnteriorAsync(DarDeBajaCentroSinFinAsync, carneRetirado: true, centroDeBaja: true);

    [Fact]
    public async Task Al_cerrar_el_unico_contrato_del_Trabajador_en_el_Centro_el_QR_permite_salir_pero_no_volver_a_entrar() =>
        await SalirConElCarneAnteriorAsync(async () =>
        {
            await using var contexto = Contexto(_tce.Id);
            (await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoSinFin)).Finalizar(_hoy.AddDays(-1), _hoy);
            await contexto.SaveChangesAsync();
        }, carneRetirado: true, centroDeBaja: false);

    private async Task SalirConElCarneAnteriorAsync(Func<Task> pierdeElAcceso, bool carneRetirado, bool centroDeBaja, bool daAcceso = false)
    {
        var fila = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Single(f => f.CredencialId == _credencialReemitida);
        var directorio = Directory.CreateTempSubdirectory("carne-tec-");
        try
        {
            var firmante = new FirmanteCredencialAcceso(
                new LlaveroCredencialAcceso(Path.Combine(directorio.FullName, "llavero.json"), new EphemeralDataProtectionProvider()),
                Options.Create(new OpcionesFirmaCredencialAcceso()));
            var token = firmante.Firmar(new CredencialParaFirmar(fila.CredencialId, fila.Serie!.Value,
                [new CentroConFechaMaxima(fila.CentroId, _hoy.AddDays(1))])).Single();
            var portero = Guid.NewGuid();
            await using (var tce = Contexto(_tce.Id))
            {
                var contrato = await tce.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoSinFin);
                var participacion = contrato.ParticipacionVigenteDe(_tec.Id, _hoy)!;
                var lugar = new RegistroAcceso.LugarRegistroAcceso(fila.CentroId, contrato.Id, participacion.EmpresaContratistaId, participacion.Id);
                var sujeto = new RegistroAcceso.Sujeto(fila.CredencialId, _tec.Id, fila.TrabajadorOrigenId, "Trabajador ficticio de Montajes Moncayo");
                var hora = DateTime.UtcNow.AddMinutes(-5);
                tce.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(portero, fila.CentroId));
                tce.RegistrosAcceso.Add(RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
                    lugar, sujeto, VeredictoRegistroAcceso.Autorizado, hora, hora, portero, null, Guid.NewGuid()));
                await tce.SaveChangesAsync();
            }

            await pierdeElAcceso();
            if (carneRetirado)
                (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Should().NotContain(f => f.CredencialId == fila.CredencialId);

            await ComprobarYSalirComoPorteriaAsync(portero, firmante, token, fila, centroDeBaja, daAcceso);
        }
        finally
        {
            directorio.Delete(recursive: true);
        }
    }

    private async Task ComprobarYSalirComoPorteriaAsync(
        Guid portero, IFirmanteCredencialAcceso firmante, string token, Fila fila, bool centroDeBaja, bool daAcceso)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, _tce.Id, _tce.Id, portero, local: true, transaccion: transaccion);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(conexion).AddInterceptors(new TenantSelladoInterceptor(tenant)).Options;
        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
        await contexto.Database.UseTransactionAsync(transaccion);

        var usuario = new CurrentUserServiceFalso(portero, Roles.ControlAcceso, tenantOrigenId: _tce.Id, papel: PapelActivo.TenantDeOrigen);
        var autorizacion = new AutorizacionInbound(usuario);
        var credenciales = new CredencialAccesoRepository(contexto);
        var asignaciones = new UsuarioControlAccesoCentroRepository(contexto);
        var registros = new RegistroAccesoRepository(contexto);
        var comprobar = new ComprobarCredencialQueryHandler(firmante, credenciales, asignaciones,
            contexto, contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(), usuario, autorizacion,
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(portero)),
            new RegistroAccesoDatoSensibleRepository(contexto, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance), registros,
            contexto, contexto);
        var resultado = await comprobar.Handle(new(token, fila.CentroId), default);
        resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
        resultado.Valor.SoloSalida.Should().Be(centroDeBaja);
        if (daAcceso)
            resultado.Valor.Resultado.Should().NotBe(ResultadoComprobacionCredencial.NoAutorizado, "la Empresa contratista se ha restaurado");
        else
            resultado.Valor.Resultado.Should().Be(centroDeBaja
                ? ResultadoComprobacionCredencial.CredencialNoValida : ResultadoComprobacionCredencial.NoAutorizado);
        if (!centroDeBaja)
            resultado.Valor.DentroDesdeUtc.Should().NotBeNull("sigue dentro y puede salir");

        var salir = new RegistrarSalidaCommandHandler(firmante, credenciales, asignaciones, contexto, contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), usuario, autorizacion, registros, new TransaccionDeComando(contexto), TimeProvider.System);
        var salida = await salir.Handle(new(token, fila.CentroId, Guid.NewGuid(), resultado.Valor.EntradaAbiertaId!.Value), default);
        salida.EsExitoso.Should().BeTrue(salida.Error.Codigo);
        (await contexto.RegistrosAcceso.AsNoTracking().Where(r => r.CredencialId == fila.CredencialId && r.CentroId == fila.CentroId)
            .OrderBy(r => r.OcurridoEnUtc).Select(r => r.Tipo).ToListAsync()).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
        if (centroDeBaja)
            return;

        var entrar = new RegistrarEntradaCommandHandler(firmante, credenciales, asignaciones, contexto, contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), usuario, autorizacion, registros, new TransaccionDeComando(contexto), TimeProvider.System);
        var entrada = await entrar.Handle(new(token, fila.CentroId, Guid.NewGuid()), default);
        if (!daAcceso)
        {
            entrada.Error.Codigo.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada.Codigo, "ya no puede volver a entrar");
            return;
        }

        entrada.EsExitoso.Should().BeTrue(entrada.Error.Codigo);
        (await contexto.RegistrosAcceso.AsNoTracking().CountAsync(r => r.CredencialId == fila.CredencialId && r.CentroId == fila.CentroId
            && r.Tipo == TipoRegistroAcceso.Entrada)).Should().Be(2, "la de antes de la baja y la de ahora");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_ficha_vigente_se_conserva_la_denegacion_pero_no_se_emite_ni_se_muestra_el_carne(bool anonimizar)
    {
        var antes = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Select(f => f.TrabajadorOrigenId).ToList();
        antes.Should().Contain([_conCarne, _revocado, _reemitido], "control de partida");

        await using (var contexto = Contexto(_tec.Id))
        {
            var trabajador = await contexto.Trabajadores.SingleAsync(t => t.Id == _conCarne);
            if (anonimizar)
                trabajador.Anonimizar(DateTime.UtcNow);
            else
                trabajador.MarcarComoEliminado(_usuarioTec);
            foreach (var id in new[] { _revocado, _credencialEliminada, _sinEvidencia })
                (await contexto.Trabajadores.SingleAsync(t => t.Id == id)).MarcarComoEliminado(_usuarioTec);
            await contexto.SaveChangesAsync();
        }

        var despues = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Select(f => f.TrabajadorOrigenId).ToList();
        despues.Should().NotContain(_conCarne);
        despues.Should().NotContain(_revocado, "el Trabajador está eliminado");
        despues.Should().Contain(_reemitido, "control: la credencial de un Trabajador vivo del mismo Tenant TEC sigue saliendo");

        (await LeerAsignaciones(_tce.Id)).Should().BeEmpty("la denegación no autoriza acciones");
        // El control conserva una credencial Emitida y la asignación confirmada, pero pierde la ficha y su única evidencia Aceptada.
        await using var destino = Contexto(_tce.Id);
        var rechazada = await destino.EvidenciasInbound.SingleAsync(e => e.TrabajadorOrigenId == _reemitido);
        rechazada.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _gestorTce, Despues);
        await destino.SaveChangesAsync();
        await using var tec = Contexto(_tec.Id);
        (await tec.Trabajadores.SingleAsync(t => t.Id == _reemitido)).MarcarComoEliminado(_usuarioTec);
        await tec.SaveChangesAsync();

        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using (var lectura = await conexion.BeginTransactionAsync())
        {
            var conCotejo = await LeerAsignaciones(lectura, _tce.Id, cotejar: true, todosLosTrabajadores: true);
            conCotejo.Should().BeEquivalentTo([
                new AsignacionIndividualConfirmada(_conCarne, _contratoSinFin, _centroSinFin, true, true),
                new AsignacionIndividualConfirmada(_conCarne, _contratoConFin, _centroConFin, true, true)],
                "sin ficha vigente solo se deniega una credencial Emitida y no eliminada con evidencia Aceptada");
        }
        (await LeerAsignaciones(_otroTec.Id, cotejar: true)).Should().BeEmpty();

        var evidencia = await destino.EvidenciasInbound.SingleAsync(e => e.ContratoAccesoId == _contratoSinFin && e.TrabajadorOrigenId == _conCarne);
        await using var escritura = await conexion.BeginTransactionAsync();
        (await LeerAsignaciones(escritura, _tce.Id, evidenciaParaEmitir: evidencia.Id)).Should().BeEmpty();
        await escritura.RollbackAsync();

        var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.TrabajadorId == _conCarne
            && a.ContratoAccesoId == _contratoConFin);
        asignacion.Retirar(_usuarioTec, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        (await LeerAsignaciones(_tce.Id, _centroConFin, cotejar: true)).Should().BeEmpty();
        await AlterarComoPropietarioAsync(
            """UPDATE public."ParticipacionesContratoAcceso" SET "EstaEliminado" = true WHERE "ContratoAccesoId" = @contrato""",
            _contratoSinFin);
        (await LeerAsignaciones(_tce.Id, cotejar: true)).Should().BeEmpty();
    }

    [Fact]
    public async Task Una_credencial_revocada_sale_no_disponible_sin_serie_ni_fecha()
    {
        var fila = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Should().ContainSingle(f => f.TrabajadorOrigenId == _revocado).Subject;

        fila.Should().Be(new Fila(_credencialRevocada, _tce.Id, _tce.Nombre, _revocado, false, null, _centroSinFin,
            "Nave logística norte", null, fila.FechaDatosUtc));
    }

    [Fact]
    public async Task La_Emitida_gana_sobre_una_revocada_posterior_del_mismo_Trabajador()
    {
        var filas = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Where(f => f.TrabajadorOrigenId == _reemitido).ToList();

        filas.Should().ContainSingle().Which.Should().Match<Fila>(f => f.CredencialId == _credencialReemitida && f.Disponible && f.Serie == 1);
        filas.Should().NotContain(f => f.CredencialId == _credencialRevocadaPosterior, "una sola credencial por Trabajador y Tenant TCE");
    }

    [Fact]
    public async Task Sin_evidencia_en_un_contrato_que_pasa_el_gate_eliminada_o_de_otro_origen_no_sale()
    {
        var credenciales = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Select(f => f.CredencialId).ToList();

        credenciales.Should().Contain(_credencialConCarne, "control: la credencial que pasa el gate sí se lee");
        foreach (var (caso, credencial) in _credencialesExcluidas)
        {
            credenciales.Should().NotContain(credencial, caso);
            (await CredencialExisteAsync(credencial)).Should().BeTrue($"control: la credencial «{caso}» existe y la quita la función");
        }
    }

    [Fact]
    public async Task Otro_Tenant_TEC_no_ve_nada_aunque_la_GUC_diga_el_Tenant_TEC_vinculado()
    {
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty(
            "ni siquiera su credencial con evidencia colgada del contrato vinculado a otro Tenant TEC");

        // La conexión puede escribir app.tenant_id, pero no firmar el contexto: el Tenant TEC sale del token.
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec, $"SET LOCAL app.tenant_id = '{_tec.Id}';")).Should().BeEmpty();
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Should().NotBeEmpty("control: con su propio token, el Tenant TEC sí lee");
    }

    [Theory]
    [InlineData("SELECT * FROM " + Funcion, false)]
    [InlineData("SELECT * FROM public.app_inbound_tce_asignaciones_confirmadas(@tec, NULL, NULL)", true)]
    [InlineData("SELECT * FROM public.app_inbound_tce_asignaciones_confirmadas_para_cupo(@tec, NULL, NULL)", true)]
    [InlineData("SELECT * FROM public.app_inbound_tce_coteja_identidad(@tec, NULL, NULL, NULL)", true)]
    public async Task Sin_contexto_firmado_o_sin_usuario_lanza_42501(string consulta, bool esLecturaTce)
    {
        var tenant = esLecturaTce ? _tce.Id : _tec.Id;
        foreach (var firmar in new Func<NpgsqlConnection, NpgsqlTransaction, Task>[]
                 {
                     (_, _) => Task.CompletedTask,
                     (conexion, transaccion) => ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, local: true, transaccion: transaccion),
                 })
        {
            await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
            await conexion.OpenAsync();
            await using var transaccion = await conexion.BeginTransactionAsync();
            await firmar(conexion, transaccion);
            await using var comando = new NpgsqlCommand(consulta, conexion, transaccion);
            if (esLecturaTce)
                comando.Parameters.AddWithValue("tec", _tec.Id);

            var excepcion = await Assert.ThrowsAsync<PostgresException>(() => comando.ExecuteNonQueryAsync());

            excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            excepcion.MessageText.Should().StartWith("Sin contexto firmado con Tenant y usuario");
        }
    }

    [Fact]
    public async Task Ninguna_columna_del_resultado_identifica_a_una_persona_del_Tenant_TCE_ni_da_el_motivo()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"""
            SELECT a.nombre
              FROM pg_proc p, unnest(p.proargnames, p.proargmodes) WITH ORDINALITY AS a(nombre, modo, orden)
             WHERE p.oid = '{Funcion}'::regprocedure AND a.modo = 't'
             ORDER BY a.orden;
            """, conexion);
        var columnas = new List<string>();
        await using (var lector = await comando.ExecuteReaderAsync())
        {
            while (await lector.ReadAsync())
                columnas.Add(lector.GetString(0));
        }

        columnas.Should().Equal("CredencialId", "TenantTceId", "TenantTceNombre", "TrabajadorOrigenId", "Disponible", "Serie",
            "CentroId", "CentroNombre", "VigenteHasta", "FechaDatosUtc");
        columnas.Should().NotContain(c => c.Contains("Usuario", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Motivo", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Sujeto", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Documento", StringComparison.OrdinalIgnoreCase)
                                          || c.Contains("Token", StringComparison.OrdinalIgnoreCase),
            "P-4: ni quién emitió o revocó, ni por qué, ni la instantánea del sujeto; y el token lo firma la aplicación");
    }

    [Fact]
    public async Task Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""
            SELECT p.prosecdef, p.proconfig, p.provolatile::text, p.pronargs,
                   p.proowner = (SELECT c.relowner FROM pg_class c WHERE c.oid = 'public."CredencialesAcceso"'::regclass),
                   COALESCE((SELECT bool_or(a.grantee = 0) FROM aclexplode(p.proacl) a), true),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE')
            FROM pg_proc p WHERE p.oid = '{Funcion}'::regprocedure;
            """, conexion);

        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue("sin SECURITY DEFINER no leería nada del Tenant TCE");
        lector.GetFieldValue<string[]>(1).Should().Equal(["search_path=pg_catalog, pg_temp"]);
        lector.GetString(2).Should().Be("v", "lee clock_timestamp() para la fecha de los datos y el gate de la línea Inbound");
        lector.GetInt16(3).Should().Be(0, "ningún parámetro elige el Tenant TEC");
        lector.GetBoolean(4).Should().BeTrue("lee con el propietario de las tablas");
        lector.GetBoolean(5).Should().BeFalse("PUBLIC no la ejecuta");
        lector.GetBoolean(6).Should().BeTrue();
        lector.GetBoolean(7).Should().BeFalse("Soporte TALVEG no lee las credenciales de un Tenant TEC");
        lector.GetBoolean(8).Should().BeFalse();
    }

    // La plantilla trae el control de generación sobre el carné y el cotejo. Su Down comprueba
    // ambas definiciones y bloquea las tablas antes de que las migraciones anteriores las sustituyan.
    private static async Task BajarGeneracionAsync(NpgsqlConnection conexion)
    {
        await using var transaccion = await conexion.BeginTransactionAsync();
        var operaciones = new ControlaGeneracionDeIdentidad().DownOperations;
        Assert.NotEmpty(operaciones);
        foreach (var operacion in operaciones)
        {
            var down = Assert.IsType<SqlOperation>(operacion);
            await using var comando = new NpgsqlCommand(down.Sql, conexion, transaccion);
            await comando.ExecuteNonQueryAsync();
        }
        await transaccion.CommitAsync();
    }

    [Fact]
    public async Task El_ciclo_de_migracion_restaura_definiciones_y_privilegios_en_PostgreSQL()
    {
        var migracion = new AnadeAsignacionConfirmadaParaTce();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await BajarGeneracionAsync(conexion);
        await using var transaccion = await conexion.BeginTransactionAsync();

        async Task EjecutarAsync(string sql)
        {
            await using var comando = new NpgsqlCommand(sql, conexion, transaccion);
            await comando.ExecuteNonQueryAsync();
        }

        Task<FuncionEnCatalogo?> CatalogoAsync(string firma) => FuncionEnCatalogoAsync(conexion, transaccion, firma);

        // La base del fixture tiene aplicadas también las migraciones posteriores: su Down la devuelve al Up de esta.
        foreach (var operacion in new AlineaCierreRealLecturasInboundConAptitud().DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(operacion.Sql);
        var qrAplicado = Assert.IsType<FuncionEnCatalogo>(await CatalogoAsync(Funcion));
        var asignacionesAplicadas = Assert.IsType<FuncionEnCatalogo>(await CatalogoAsync(FuncionAsignacionesTce));
        qrAplicado.Definicion.Should().Contain("app_inbound_trabajadores_del_contrato");
        asignacionesAplicadas.Should().Match<FuncionEnCatalogo>(f => f.Runtime && !f.Soporte && !f.Aprovisionamiento && !f.Public);

        foreach (var operacion in migracion.DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(operacion.Sql);
        (await CatalogoAsync(FuncionAsignacionesTce)).Should().BeNull();
        var qrRevertido = Assert.IsType<FuncionEnCatalogo>(await CatalogoAsync(Funcion));
        qrRevertido.PropietarioYPermisos.Should().Be(qrAplicado.PropietarioYPermisos);

        await EjecutarAsync(EndureceFuncionesDefinerInbound.CredencialesEndurecida);
        (await CatalogoAsync(Funcion)).Should().Be(qrRevertido, "el Down restaura la definición de la migración anterior");

        foreach (var operacion in migracion.UpOperations.OfType<SqlOperation>())
            await EjecutarAsync(operacion.Sql);
        (await CatalogoAsync(Funcion)).Should().Be(qrAplicado);
        (await CatalogoAsync(FuncionAsignacionesTce)).Should().Be(asignacionesAplicadas);
        await transaccion.RollbackAsync();
    }

    [Fact]
    public async Task El_Down_del_carne_restaura_la_lectura_anterior_y_el_Up_solo_excluye_los_Centros_de_baja()
    {
        await DarDeBajaCentroSinFinAsync();
        var migracion = new ExcluyeCentrosDeBajaDelCarneTec();
        var down = Assert.IsType<SqlOperation>(Assert.Single(migracion.DownOperations));
        var up = Assert.IsType<SqlOperation>(Assert.Single(migracion.UpOperations));
        down.Sql.Should().Be(AlineaCierreRealLecturasInboundConAptitud.CredencialesAlineada);
        const string filtro = " AND NOT ce.\"EstaEliminado\"";
        up.Sql.Should().Contain(filtro).And.Contain(LecturaInboundPorParticipacion.ParticipacionVigenteDelTenantTec.ReplaceLineEndings("\n"));
        up.Sql.Remove(up.Sql.IndexOf(filtro, StringComparison.Ordinal), filtro.Length).Should().Be(down.Sql);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await BajarGeneracionAsync(conexion);
        // El carné aún incluye el filtro de Participación. Volver al que dejó identidad.
        await using (var comando = new NpgsqlCommand(
            Assert.IsType<SqlOperation>(new LimitaAccesoALaParticipacionDeLaEmpleadora().DownOperations[^1]).Sql, conexion))
            await comando.ExecuteNonQueryAsync();
        var identidad = new ContrastaIdentidadCredencialAcceso();
        var vigente = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(conexion, null, Funcion));
        var asignaciones = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(conexion, null, FuncionAsignacionesTce));
        var cotejo = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(conexion, null, FuncionCotejo));
        var volver = Assert.IsType<SqlOperation>(identidad.DownOperations.Last());
        volver.Sql.Should().Be(up.Sql, "el Down de identidad recupera la última definición del carné");
        foreach (var operacion in identidad.DownOperations.OfType<SqlOperation>())
        {
            await using var comando = new NpgsqlCommand(operacion.Sql, conexion);
            await comando.ExecuteNonQueryAsync();
        }
        (await FuncionEnCatalogoAsync(conexion, null, FuncionCotejo)).Should().BeNull();
        (await FuncionEnCatalogoAsync(conexion, null, FuncionAsignacionesTce)).Should().Be(asignaciones);
        var aplicada = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(conexion, null, Funcion));
        aplicada.PropietarioYPermisos.Should().Be(vigente.PropietarioYPermisos);
        aplicada.Definicion.Should().Contain(filtro);
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Should().NotContain(f => f.CentroId == _centroSinFin);

        await using (var comando = new NpgsqlCommand(down.Sql, conexion))
            await comando.ExecuteNonQueryAsync();
        (await FuncionEnCatalogoAsync(conexion, null, Funcion)).Should().Be(aplicada with
        {
            Definicion = aplicada.Definicion.Replace(filtro, "", StringComparison.Ordinal)
        }, "el Down conserva propietario, permisos y el resto de la definición");
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Where(f => f.CredencialId == _credencialConCarne)
            .Select(f => f.CentroId).Should().BeEquivalentTo([_centroSinFin, _centroConFin]);

        await using (var comando = new NpgsqlCommand(up.Sql, conexion))
            await comando.ExecuteNonQueryAsync();
        (await FuncionEnCatalogoAsync(conexion, null, Funcion)).Should().Be(aplicada);
        foreach (var operacion in identidad.UpOperations.OfType<SqlOperation>())
        {
            await using var comando = new NpgsqlCommand(operacion.Sql, conexion);
            await comando.ExecuteNonQueryAsync();
        }
        (await FuncionEnCatalogoAsync(conexion, null, Funcion)).Should().Be(vigente);
        (await FuncionEnCatalogoAsync(conexion, null, FuncionAsignacionesTce)).Should().Be(asignaciones);
        (await FuncionEnCatalogoAsync(conexion, null, FuncionCotejo)).Should().Be(cotejo);
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Should().ContainSingle().Which.CentroId.Should().Be(_centroConFin);
    }

    /// <summary>
    /// AlineaCierreRealLecturasInboundConAptitud, ejecutando sus <see cref="SqlOperation"/> (sin IMigrator: la base de
    /// pruebas es un clon de la plantilla ya migrada). El Down vuelve a dar el contrato Finalizado el día de su cierre real
    /// en la lectura del Tenant TCE y a quitar del carné el Activo con cierre real; el Up lo alinea de nuevo. Propietario,
    /// privilegios, SECURITY DEFINER y search_path no cambian en ninguno de los dos sentidos.
    /// </summary>
    [Fact]
    public async Task El_Up_y_el_Down_de_la_alineacion_con_la_aptitud_cambian_solo_el_predicado_del_cierre_real()
    {
        var migracion = new AlineaCierreRealLecturasInboundConAptitud();
        // Cada sesión estrena las funciones tras el CREATE OR REPLACE, sin la versión de PL/pgSQL en caché.
        // Fijamos now() en las tres antes de sembrar el cierre irreversible. En READ COMMITTED las tres ven
        // la siembra y las sustituciones confirmadas después por la conexión propietaria.
        var cadenaRuntime = BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena);
        await using var runtime = new NpgsqlConnection(cadenaRuntime);
        await using var runtimeDown = new NpgsqlConnection(cadenaRuntime);
        await using var runtimeUp = new NpgsqlConnection(cadenaRuntime);
        await runtime.OpenAsync();
        await runtimeDown.OpenAsync();
        await runtimeUp.OpenAsync();
        var inicial = await runtime.BeginTransactionAsync();
        var diaInicial = await DiaDeLecturaAsync(inicial);
        var down = await runtimeDown.BeginTransactionAsync();
        var diaDown = await DiaDeLecturaAsync(down);
        await using var lecturaUp = await runtimeUp.BeginTransactionAsync();
        var hoy = await DiaDeLecturaAsync(lecturaUp);

        async Task<NpgsqlTransaction> AlinearAsync(NpgsqlTransaction transaccion, DateOnly dia)
        {
            if (dia == hoy)
                return transaccion;
            // Solo si cambió el día de Madrid mientras se abrían las tres lecturas.
            var sesion = transaccion.Connection!;
            await transaccion.DisposeAsync();
            return await sesion.BeginTransactionAsync();
        }

        await using var lectura = await AlinearAsync(inicial, diaInicial);
        await using var lecturaDown = await AlinearAsync(down, diaDown);
        (await DiaDeLecturaAsync(lectura)).Should().Be(hoy);
        (await DiaDeLecturaAsync(lecturaDown)).Should().Be(hoy);
        await using (var tce = Contexto(_tce.Id))
        {
            (await tce.ContratosAcceso.SingleAsync(c => c.Id == _contratoConFin)).Finalizar(hoy);
            await tce.SaveChangesAsync();
        }
        await AlterarComoPropietarioAsync(
            $"""UPDATE public."ContratosAcceso" SET "FechaCierreReal" = DATE '{hoy:yyyy-MM-dd}' WHERE "Id" = @contrato AND "Estado" = 'Activo'""",
            _contratoSinFin);
        var asignacionSinFin = new AsignacionIndividualConfirmada(_conCarne, _contratoSinFin, _centroSinFin);
        var asignacionFinalizada = new AsignacionIndividualConfirmada(_conCarne, _contratoConFin, _centroConFin);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        async Task EjecutarAsync(IEnumerable<SqlOperation> operaciones)
        {
            foreach (var operacion in operaciones)
            {
                await using var comando = new NpgsqlCommand(operacion.Sql, conexion);
                await comando.ExecuteNonQueryAsync();
            }
        }

        await BajarGeneracionAsync(conexion);
        await EjecutarAsync(new LimitaAccesoALaParticipacionDeLaEmpleadora().DownOperations.OfType<SqlOperation>());
        await EjecutarAsync(new LimitaAccesoAlPeriodoEnLaEmpresa().DownOperations.OfType<SqlOperation>());
        // La plantilla ya incluye la baja de Centros. Partimos de la definición que dejó la alineación del cierre real.
        await EjecutarAsync(new ContrastaIdentidadCredencialAcceso().DownOperations.OfType<SqlOperation>());
        await EjecutarAsync(new ExcluyeCentrosDeBajaDelCarneTec().DownOperations.OfType<SqlOperation>());
        var qrAlineado = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(conexion, null, Funcion));
        var tceAlineada = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(conexion, null, FuncionAsignacionesTce));
        (await LeerAsignaciones(lectura, _tce.Id)).Should().Equal([asignacionSinFin], "Up: el Finalizado no cuenta el día de su cierre");
        (await CentrosDelCarneAsync(lectura)).Should().Equal([_centroSinFin], "Up: el Activo con cierre real de hoy sale en el carné");
        await lectura.RollbackAsync();

        await EjecutarAsync(migracion.DownOperations.OfType<SqlOperation>());
        (await DiaDeLecturaAsync(lecturaDown)).Should().Be(hoy);
        var qrAnterior = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(conexion, null, Funcion));
        var tceAnterior = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(conexion, null, FuncionAsignacionesTce));
        qrAnterior.Definicion.Should().NotBe(qrAlineado.Definicion);
        tceAnterior.Definicion.Should().NotBe(tceAlineada.Definicion);
        (qrAnterior with { Definicion = "" }).Should().Be(qrAlineado with { Definicion = "" }, "el Down no toca propietario ni privilegios");
        (tceAnterior with { Definicion = "" }).Should().Be(tceAlineada with { Definicion = "" }, "el Down no toca propietario ni privilegios");
        (await LeerAsignaciones(lecturaDown, _tce.Id)).Should().BeEquivalentTo([asignacionSinFin, asignacionFinalizada],
            "Down: la lectura del Tenant TCE vuelve a dar el Finalizado el día de su cierre real");
        (await CentrosDelCarneAsync(lecturaDown)).Should().BeEmpty("Down: el carné vuelve a excluir el Activo con cierre real");
        await lecturaDown.RollbackAsync();

        await EjecutarAsync(migracion.UpOperations.OfType<SqlOperation>());
        (await DiaDeLecturaAsync(lecturaUp)).Should().Be(hoy);
        (await FuncionEnCatalogoAsync(conexion, null, Funcion)).Should().Be(qrAlineado);
        (await FuncionEnCatalogoAsync(conexion, null, FuncionAsignacionesTce)).Should().Be(tceAlineada);
        foreach (var definicion in new[] { qrAlineado.Definicion, tceAlineada.Definicion })
        {
            definicion.Should().Contain("SECURITY DEFINER").And.Contain("SET search_path TO 'pg_catalog', 'pg_temp'");
        }
        (await LeerAsignaciones(lecturaUp, _tce.Id)).Should().Equal([asignacionSinFin]);
        (await CentrosDelCarneAsync(lecturaUp)).Should().Equal([_centroSinFin]);
    }

    [Fact]
    public async Task Sonda_el_carne_sigue_a_la_Participacion_de_la_empleadora()
    {
        var migracion = new LimitaAccesoALaParticipacionDeLaEmpleadora();
        const string cif = "B10380202";
        await using var con = new NpgsqlConnection(_cadena);
        await con.OpenAsync();
        async Task<int> Sql(string sql) { await using var c = new NpgsqlCommand(sql, con); return await c.ExecuteNonQueryAsync(); }
        (await Sql($"""UPDATE public."Empresas" SET "Cif"='{cif}' WHERE "Id" = (SELECT COALESCE("EmpresaId","SubcontrataId") FROM public."Trabajadores" WHERE "Id"='{_conCarne}')""")).Should().Be(1);
        async Task<List<Guid>> Carne() => (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Where(f => f.CredencialId == _credencialConCarne).Select(f => f.CentroId).Order().ToList();
        async Task<List<Guid>> Puerta() => (await LeerAsignaciones(_tce.Id)).Select(x => x.CentroId).Order().ToList();
        var ambos = new[] { _centroSinFin, _centroConFin }.Order().ToList();
        (await Carne()).Should().Equal(ambos, "partida"); (await Puerta()).Should().Equal(ambos);

        Guid empleadora;
        await using (var tce = Contexto(_tce.Id))
        {
            var otra = Empresa.CrearComoContraparte("Otra Empresa del contrato", "B10380202");
            tce.Empresas.Add(otra);
            await tce.SaveChangesAsync();
            var contrato = await tce.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoSinFin);
            empleadora = otra.Id;
            contrato.AnadirParticipacion(otra.Id, contrato.FechaInicio);
            await tce.SaveChangesAsync();
        }
        (await Carne()).Should().Equal(ambos, "dos Empresas activas");
        await using (var tce = Contexto(_tce.Id))
        {
            var contrato = await tce.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoSinFin);
            contrato.RetirarParticipacion(empleadora, _hoy.AddDays(-1), _gestorTce, DateTime.UtcNow);
            await tce.SaveChangesAsync();
        }
        (await Carne()).Should().Equal(new[] { _centroConFin }, "retirada: el carne no ofrece el Centro");
        (await Puerta()).Should().Equal(new[] { _centroConFin }, "retirada: la puerta tampoco");

        var conGeneracion = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(con, null, Funcion));
        await BajarGeneracionAsync(con);
        var vigente = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(con, null, Funcion));
        var puerta = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(con, null, FuncionAsignacionesTce));
        foreach (var o in migracion.DownOperations.OfType<SqlOperation>()) await Sql(o.Sql);
        var antes = Assert.IsType<FuncionEnCatalogo>(await FuncionEnCatalogoAsync(con, null, Funcion));
        (antes with { Definicion = "" }).Should().Be(vigente with { Definicion = "" }, "propietario y permisos");
        antes.Definicion.Should().NotBe(vigente.Definicion);
        (await Carne()).Should().Equal(ambos, "el Down devuelve el acceso");
        foreach (var o in migracion.UpOperations.OfType<SqlOperation>()) await Sql(o.Sql);
        (await FuncionEnCatalogoAsync(con, null, Funcion)).Should().Be(vigente);
        (await FuncionEnCatalogoAsync(con, null, FuncionAsignacionesTce)).Should().Be(puerta);
        foreach (var o in new ControlaGeneracionDeIdentidad().UpOperations.Cast<SqlOperation>()) await Sql(o.Sql);
        (await FuncionEnCatalogoAsync(con, null, Funcion)).Should().Be(conGeneracion);
        (await Carne()).Should().Equal(_centroConFin);

        await using (var tce = Contexto(_tce.Id))
        {
            var contrato = await tce.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoSinFin);
            contrato.AnadirParticipacion(empleadora, _hoy, TratamientoRequisitosReingreso.Conservar, _gestorTce, DateTime.UtcNow);
            await tce.SaveChangesAsync();
        }
        (await Carne()).Should().Equal(ambos, "reingreso"); (await Puerta()).Should().Equal(ambos);
    }

    private static async Task<FuncionEnCatalogo?> FuncionEnCatalogoAsync(
        NpgsqlConnection conexion, NpgsqlTransaction? transaccion, string firma)
    {
        await using var comando = new NpgsqlCommand(
            """
            SELECT pg_get_functiondef(p.oid), pg_get_userbyid(p.proowner) || ' ' || COALESCE(p.proacl::text, ''),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE'),
                   EXISTS (SELECT 1 FROM aclexplode(COALESCE(p.proacl, acldefault('f', p.proowner))) a
                            WHERE a.grantee = 0 AND a.privilege_type = 'EXECUTE')
              FROM pg_proc p
             WHERE p.oid = to_regprocedure(@firma)
            """, conexion, transaccion);
        comando.Parameters.AddWithValue("firma", firma);
        await using var lector = await comando.ExecuteReaderAsync();
        // Fin de línea normalizado: unas definiciones llegan de constantes en bruto (CRLF en un checkout de Windows) y otras
        // de migraciones que normalizan a LF, y pg_get_functiondef conserva el \r del cuerpo.
        return await lector.ReadAsync()
            ? new FuncionEnCatalogo(lector.GetString(0).ReplaceLineEndings("\n"), lector.GetString(1),
                lector.GetBoolean(2), lector.GetBoolean(3), lector.GetBoolean(4), lector.GetBoolean(5))
            : null;
    }

    private sealed record FuncionEnCatalogo(string Definicion, string PropietarioYPermisos,
        bool Runtime, bool Soporte, bool Aprovisionamiento, bool Public);

    [Fact]
    public async Task El_lector_de_Infrastructure_traduce_las_filas_de_la_funcion()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tec.Id, tenantOrigenId: _tec.Id, usuarioId: _usuarioTec,
            local: true, transaccion: transaccion);
        var tenant = new TenantActualAmbiental { TenantId = _tec.Id };
        await using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion).Options, new EphemeralDataProtectionProvider(), tenant);
        await contexto.Database.UseTransactionAsync(transaccion);

        var credenciales = await new LectorCredencialesTecEnBase(contexto).CredencialesAsync();

        credenciales.Select(c => c.CredencialId).Distinct().Should().BeEquivalentTo(
            new[] { _credencialConCarne, _credencialRevocada, _credencialReemitida });
        var conFin = credenciales.Single(c => c.CredencialId == _credencialConCarne && c.CentroId == _centroConFin);
        conFin.Should().Be(new CredencialTecDto(_credencialConCarne, _tce.Id, _tce.Nombre, _conCarne, true, 1, _centroConFin,
            "Nave logística sur", _finContrato, conFin.FechaDatosUtc));
        conFin.FechaDatosUtc.Kind.Should().Be(DateTimeKind.Utc);
        credenciales.Single(c => c.CredencialId == _credencialRevocada).Should().Match<CredencialTecDto>(
            c => !c.Disponible && c.Serie == null && c.VigenteHasta == null);
        credenciales.Should().NotContain(c => c.CentroId == _centroFinalizado);
    }

    private sealed record Fila(
        Guid CredencialId, Guid TenantTceId, string TenantTceNombre, Guid TrabajadorOrigenId, bool Disponible, int? Serie,
        Guid CentroId, string CentroNombre, DateOnly? VigenteHasta, DateTime FechaDatosUtc);

    private async Task<List<Fila>> LeerComoRuntimeAsync(Guid tenant, Guid usuario, string? antes = null)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        return await LeerComoRuntimeAsync(transaccion, tenant, usuario, antes);
    }

    private async Task<List<Fila>> LeerComoRuntimeAsync(NpgsqlTransaction transaccion, Guid tenant, Guid usuario, string? antes = null)
    {
        var conexion = transaccion.Connection!;
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);

        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");
        if (antes is not null)
        {
            await using var previo = new NpgsqlCommand(antes, conexion, transaccion);
            await previo.ExecuteNonQueryAsync();
        }

        await using var comando = new NpgsqlCommand($"SELECT * FROM {Funcion};", conexion, transaccion);
        var filas = new List<Fila>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
        {
            filas.Add(new Fila(
                lector.GetGuid(0), lector.GetGuid(1), lector.GetString(2), lector.GetGuid(3), lector.GetBoolean(4),
                lector.IsDBNull(5) ? null : lector.GetInt32(5), lector.GetGuid(6), lector.GetString(7),
                lector.IsDBNull(8) ? null : lector.GetFieldValue<DateOnly>(8), lector.GetFieldValue<DateTime>(9)));
        }

        return filas;
    }

    private async Task<bool> CredencialExisteAsync(Guid credencial)
    {
        // Identidad propietaria: ve las filas sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT count(*) FROM public."CredencialesAcceso" WHERE "Id" = @credencial;""", conexion);
        comando.Parameters.AddWithValue("credencial", credencial);
        return (long)(await comando.ExecuteScalarAsync())! == 1;
    }

    private async Task<bool> CentroDelContratoFinalizadoExisteAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            SELECT count(*) FROM public."ContratosAcceso"
             WHERE "CentroId" = @centro AND "Estado" = 'Finalizado' AND "TenantContratistaId" = @tec;
            """, conexion);
        comando.Parameters.AddWithValue("centro", _centroFinalizado);
        comando.Parameters.AddWithValue("tec", _tec.Id);
        return (long)(await comando.ExecuteScalarAsync())! == 1;
    }

    // DNI de prueba con su letra de control: el número de orden y la letra que le toca.
    private static string Dni(int i) => $"{i:D8}{"TRWAGMYFPDXBNJZSQVHLCKE"[i % 23]}";

    private async Task<Guid[]> TrabajadoresAsync(Guid tenant, int cuantos)
    {
        await using var contexto = Contexto(tenant);
        var propia = new Empresa("Empresa propia del Tenant TEC", "B10380194");
        contexto.Empresas.Add(propia);
        await contexto.SaveChangesAsync();
        var trabajadores = Enumerable.Range(0, cuantos)
            .Select(i => Trabajador.DeEmpresa(propia.Id, $"Trabajador {i}", "Prueba", Dni(i))).ToArray();
        contexto.Trabajadores.AddRange(trabajadores);
        await contexto.SaveChangesAsync();
        return trabajadores.Select(t => t.Id).ToArray();
    }

    private CredencialAcceso Emitir(Guid tenantOrigen, Guid trabajador, DateTime momento) =>
        CredencialAcceso.Emitir(new CredencialAcceso.Sujeto(tenantOrigen, trabajador, "Trabajador ficticio de Montajes Moncayo",
                trabajador == _reemitido ? Dni(2) : Dni(0)),
            _gestorTce, momento, serieAnterior: null);

    // Cada evidencia con su propio Documento de origen (sin FK: es un identificador del Tenant TEC) y su propia autorización.
    private EvidenciaInbound Evidencia(Guid contrato, Guid tenantOrigen, Guid tipo, Guid trabajador) =>
        EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato, tenantOrigen, Guid.NewGuid(), Guid.NewGuid()), tipo,
            new EvidenciaInbound.Sujeto(trabajador, "Trabajador ficticio de Montajes Moncayo", "00000000T"),
            _hoy.AddDays(-20), _hoy.AddDays(300), false, null,
            new EvidenciaInbound.ArchivoCopiado($"{_tce.Id:N}/evidencias/{Guid.NewGuid():N}.pdf", HuellaFicticia),
            _gestorTce, Antes);

    private static ProductoContratado LineaInbound() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        "cus_PagadorDeltaSur", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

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
