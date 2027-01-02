using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAvisosContratoNuevo;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Trabajadores.Commands.RestaurarTrabajador;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Los Commands del Administrador del Tenant TEC de B-09b, PR 2 (decidir un contrato de acceso, decidir el par y asignar o
/// retirar un Trabajador) bajo <c>cae_app_runtime</c> con contexto firmado por Tenant, con el lector, el decisor, el
/// repositorio, la auditoría y la transacción reales: lo que escriben sus handlers abre o corta en SQL la lectura del Tenant
/// TCE (C3 y C4; la migración AnadeAsignacionYCorteLecturaInbound es la autoridad), y ningún otro Tenant decide ni asigna por
/// el Tenant TEC. TCE es el Tenant del Cliente empresarial, dueño de dos contratos de acceso Pendientes de confirmar con TEC
/// y de uno con OTRO_TEC; TEC, el Tenant de la Empresa contratista y Tenant propietario de sus Documentos, que ya consintió
/// por el Command (C1) y no ha confirmado el par; OTRO_TEC, otro Tenant contratista con su propio Trabajador. La siembra deja
/// la lectura cerrada solo por C3: cada prueba la abre o la cierra únicamente con los Commands. La capacidad ParticipanteTec
/// y la Sesión Privilegiada las prueba Application (<c>DecisionesTenantTecHandlersTests</c>); aquí la puerta deja pasar y no
/// hay sesión.
/// </summary>
public class DecisionesTenantTecCommandsBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Tenant _otroTec = new("Tenant de otra Empresa contratista");
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly Guid _adminTce = Guid.NewGuid();
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _gestorTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private const string Pagador = "cus_PagadorDecisionesTenantTec";

    private Guid _centro;
    private Guid _pendiente;
    private Guid _otroPendiente;
    private Guid _conOtroTec;
    private Guid _ana;
    private Guid _pau;
    private Guid _deEmpresa;
    private Guid _deAna;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tec, _otroTec);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioTce, _tce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _adminTce, _tce.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioTec, _tec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _gestorTec, _tec.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioOtroTec, _otroTec.Id, roles[Roles.Administrador]);

            var propia = new Empresa("Cliente empresarial propia", "B10380186");
            var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(propia, contratistaLocal);
            var centro = new Centro(propia.Id, propia.Id, "Centro de trabajo");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            Guid Pendiente(Guid tenantContratista)
            {
                var c = ContratoAcceso.Crear(propia.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null,
                    pendienteDeConfirmar: true);
                c.VincularTenantContratista(tenantContratista);
                contexto.ContratosAcceso.Add(c);
                return c.Id;
            }

            _pendiente = Pendiente(_tec.Id);
            _otroPendiente = Pendiente(_tec.Id);
            _conOtroTec = Pendiente(_otroTec.Id);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            _centro = centro.Id;
            await PedidosDelCentroDePrueba.PedirAsync(contexto, centro.Id, PedidosDelCentroDePrueba.Formacion, PedidosDelCentroDePrueba.Seguro);
        }

        Guid empresaTec;
        await using (var contexto = Contexto(_tec.Id))
        {
            var propia = new Empresa("Empresa contratista", "B10380194");
            empresaTec = propia.Id;
            contexto.Empresas.Add(propia);
            var deTrabajador = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            var deEmpresa = new TipoDocumento("Seguro de responsabilidad civil", null, false, 2, AmbitoAplicacion.Empresa,
                sensibilidad: SensibilidadDocumental.SinDatosPersonales);
            contexto.TiposDocumento.AddRange(deTrabajador, deEmpresa);
            await contexto.SaveChangesAsync();

            var ana = Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z");
            contexto.Trabajadores.Add(ana);
            await contexto.SaveChangesAsync();

            var documentoEmpresa = Documento.DeEmpresa(propia.Id, deEmpresa.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/empresa.pdf");
            var documentoAna = Documento.DeTrabajador(ana.Id, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/ana.pdf");
            contexto.Documentos.AddRange(documentoEmpresa, documentoAna);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            (_ana, _deEmpresa, _deAna) = (ana.Id, documentoEmpresa.Id, documentoAna.Id);
        }

        await using (var contexto = Contexto(_otroTec.Id))
        {
            var propia = new Empresa("Otra Empresa contratista", "B10380236");
            contexto.Empresas.Add(propia);
            await contexto.SaveChangesAsync();
            var pau = Trabajador.DeEmpresa(propia.Id, "Pau", "Vidal", "00000004G");
            contexto.Trabajadores.Add(pau);
            await contexto.SaveChangesAsync();
            _pau = pau.Id;
        }

        // C1 por el Command; C3 queda abierta: los contratos esperan y el par no está decidido.
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Dar().Handle(new DarConsentimientoLecturaCommand(
            TextoAutorizacionUnica.Vigente.Version, new EmpresaAutorizanteTec("Empresa contratista", "B10380194", empresaTec)), default)))
            .EsExitoso.Should().BeTrue();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task La_propuesta_local_exige_contrato_activo_y_permite_retirar_tras_perder_la_Participacion()
    {
        var empresa = Empresa.CrearComoContraparte("Instalaciones", "B10380210");
        await using (var contexto = Contexto(_tec.Id))
        {
            contexto.Empresas.Add(empresa);
            await contexto.SaveChangesAsync();
        }

        var alta = new GestionarPropuestaSubcontratacionTecCommand(
            new OperacionPropuestaTec.Proponer(_pendiente, empresa.Id, _hoy.AddDays(1), "Ana", "ana@example.org"));
        alta.ToString().Should().NotContain("ana@example.org");
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Proponer().Handle(alta, default))).EsExitoso.Should().BeFalse();
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Proponer().Handle(alta, default), Roles.GestorCae))
            .EsExitoso.Should().BeFalse();
        var perdida = new PerdidaDeRespuestaDelCommit();
        var creada = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Proponer().Handle(alta, default), interceptor: perdida);
        creada.EsExitoso.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        await using (var sinCuentaPropia = Contexto(_tec.Id, _gestorTec, Roles.GestorCae))
        {
            // Mismo Tenant TEC y contexto firmado, sin pasar por la autorización del comando.
            (await sinCuentaPropia.Set<PropuestaSubcontratacionTec>().AnyAsync()).Should().BeFalse();
        }
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Proponer().Handle(alta, default))).Error.Should().Be(PropuestaTecErrores.Cambio);

        var baja = new GestionarPropuestaSubcontratacionTecCommand(new OperacionPropuestaTec.Retirar(creada.Valor));
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Proponer().Handle(baja, default)))
            .Error.Should().Be(PropuestaTecErrores.NoDisponible);
        (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Propuestas().Handle(new(), default), Roles.GestorCae)).Should().BeNull();
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Propuestas().Handle(new(), default)))!.Propuestas.Should().BeEmpty();

        await using (var contexto = Contexto(_tce.Id, _adminTce))
        {
            var otra = Empresa.CrearComoContraparte("Otra Empresa contratista", "B10380236");
            contexto.Empresas.Add(otra);
            await contexto.SaveChangesAsync();
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _pendiente);
            contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-10));
            await contexto.SaveChangesAsync();
            contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(-1), _adminTce, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        var fila = (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Propuestas().Handle(new(_pendiente), default)))!
            .Propuestas.Should().ContainSingle().Which;
        fila.Id.Should().Be(creada.Valor);
        fila.TenantTceId.Should().Be(_tce.Id);
        fila.CentroId.Should().Be(_centro);
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Propuestas().Handle(new(DespuesDe: fila.Id), default)))!
            .Propuestas.Should().BeEmpty();
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Proponer().Handle(baja, default))).EsExitoso.Should().BeTrue();
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Proponer().Handle(baja, default))).Error.Should().Be(PropuestaTecErrores.NoDisponible);
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Proponer().Handle(alta, default))).EsExitoso.Should().BeFalse();
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Propuestas().Handle(new(), default)))!.Propuestas.Should().BeEmpty();
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Propuestas().Handle(new(IncluirRetiradas: true), default)))!
            .Propuestas.Should().ContainSingle().Which.RetiradaEnUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Releer_para_retirar_con_otro_Tenant_firmado_no_devuelve_ni_bloquea_la_fila()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        var id = (await AsignarAsync(_ana)).Valor;
        await using var retirada = Contexto(_tec.Id, _usuarioTec);
        var repositorio = new DecisionesTenantTecRepository(retirada);
        var asignacion = await repositorio.ObtenerAsignacionPorIdAsync(id);
        asignacion.Should().NotBeNull();
        await using var tx = await retirada.Database.BeginTransactionAsync();
        // La entidad y EF siguen en el TEC. Solo cambia la identidad firmada de PostgreSQL.
        await ContextoRlsDePruebas.FijarAsync((NpgsqlConnection)retirada.Database.GetDbConnection(),
            _tce.Id, _tce.Id, _usuarioTce, local: true);
        (await retirada.Database.SqlQuery<Guid>($"SELECT public.app_ctx_tenant_id() AS \"Value\"").SingleAsync())
            .Should().Be(_tce.Id);
        (await repositorio.ReleerParaRetirarAsync(asignacion!)).Should().BeNull();
        retirada.Entry(asignacion!).State.Should().Be(EntityState.Detached);
        await using var propia = Contexto(_tec.Id, _usuarioTec);
        (await propia.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM public."AsignacionesTrabajadorContratoAcceso"
             WHERE "TenantId" = {_tec.Id} AND "Id" = {id} FOR KEY SHARE NOWAIT
            """).ToListAsync()).Should().Equal(id);
    }

    [Fact]
    public async Task Releer_para_retirar_retiene_solo_la_fila_elegida_hasta_el_commit()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        var id = (await AsignarAsync(_ana)).Valor;
        var otraId = (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_otroPendiente, _centro, _ana), default))).Valor;

        await using var retirada = Contexto(_tec.Id, _usuarioTec);
        await using var otra = Contexto(_tec.Id, _usuarioTec);
        await using var tx = await retirada.Database.BeginTransactionAsync();
        (await retirada.Database.SqlQuery<string>($"SELECT current_user::text AS \"Value\"").SingleAsync())
            .Should().Be("cae_app_runtime");
        var repositorio = new DecisionesTenantTecRepository(retirada);
        var asignacion = await repositorio.ObtenerAsignacionPorIdAsync(id);
        asignacion.Should().NotBeNull();
        await repositorio.BloquearAsignacionParaRetirarAsync(_pendiente, _ana);
        (await repositorio.ReleerParaRetirarAsync(asignacion!)).Should().BeSameAs(asignacion);

        // La segunda conexión no pide el cerrojo de pareja. KEY SHARE solo choca con FOR UPDATE.
        // Todavía no hay ninguna escritura que pueda explicar el bloqueo de la fila.
        // EF abre la conexión y firma el contexto de la segunda sesión. La sonda usa Npgsql
        // directamente para observar el 55P03 sin la envoltura de fallo transitorio de EF.
        await otra.Database.OpenConnectionAsync();
        var conexion = (NpgsqlConnection)otra.Database.GetDbConnection();
        async Task<List<Guid>> ProbarFilaAsync(Guid fila)
        {
            await using var comando = new NpgsqlCommand("""
                SELECT "Id" FROM public."AsignacionesTrabajadorContratoAcceso"
                 WHERE "TenantId" = @tenant AND "Id" = @fila
                 FOR KEY SHARE NOWAIT
                """, conexion);
            comando.Parameters.AddWithValue("tenant", _tec.Id);
            comando.Parameters.AddWithValue("fila", fila);
            await using var lector = await comando.ExecuteReaderAsync();
            List<Guid> ids = [];
            while (await lector.ReadAsync())
                ids.Add(lector.GetGuid(0));
            return ids;
        }

        (await ProbarFilaAsync(otraId)).Should().Equal(otraId);
        var error = await FluentActions.Awaiting(() => ProbarFilaAsync(id)).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
        await tx.CommitAsync();
        (await ProbarFilaAsync(id)).Should().Equal(id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retirar_relee_la_decision_tras_esperar_a_la_pareja_o_a_la_fila(bool esperaALaPareja)
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        var id = (await AsignarAsync(_ana)).Valor;
        var vista = new RetirarTrabajadorContratoAccesoCommand(id, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        Task<Result> RetirarAsync(RetirarTrabajadorContratoAccesoCommand comando) =>
            EjecutarAsync(_tec.Id, _usuarioTec, p => p.Retirar().Handle(comando, default));

        // La retirada usa el rol de ejecución. La conexión de siembra simula la confirmación del Tenant TCE.
        await using var bloqueo = Contexto(_tec.Id);
        await using var tx = await bloqueo.Database.BeginTransactionAsync();
        if (esperaALaPareja)
            await new DecisionesTenantTecRepository(bloqueo).BloquearAsignacionParaRetirarAsync(_pendiente, _ana);
        else
            await bloqueo.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM public."AsignacionesTrabajadorContratoAcceso" WHERE "Id" = {id} FOR UPDATE""");

        var retirada = RetirarAsync(vista);
        try
        {
            var pid = ((NpgsqlConnection)bloqueo.Database.GetDbConnection()).ProcessID;
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, retirada, "la retirada ya leyó la asignación pendiente");
            (await bloqueo.Database.ExecuteSqlAsync(
                $"""
                UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "Estado" = 'Confirmada', "DecididaEnUtc" = clock_timestamp()
                 WHERE "Id" = {id} AND "Estado" = 'PendienteDeConfirmar' AND "RetiradaEnUtc" IS NULL
                """)).Should().Be(1);
        }
        finally
        {
            await tx.CommitAsync();
        }

        (await retirada).Error.Should().Be(RetirarTrabajadorContratoAccesoCommand.EstadoCambiado);
        (await AsignacionVigenteAsync(id)).Should().BeTrue();
        (await RetirarAsync(vista with { EstadoVisto = EstadoAsignacionTrabajadorContrato.Confirmada })).EsExitoso.Should().BeTrue();
        (await AsignacionVigenteAsync(id)).Should().BeFalse();
    }

    [Fact]
    public async Task Retirar_con_el_contrato_oculto_impide_que_la_reincorporacion_reanude_la_lectura_de_Ana()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        var asignada = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default));
        asignada.EsExitoso.Should().BeTrue();
        await LeeAsync([_deEmpresa, _deAna], "control con la asignación confirmada por el Tenant TCE");

        (await OcultasAsync(_tec.Id, _usuarioTec)).Should().BeEmpty();

        await using (var contexto = Contexto(_tce.Id, _adminTce))
        {
            var otra = Empresa.CrearComoContraparte("Otra Empresa contratista", "B10380236");
            contexto.Empresas.Add(otra);
            await contexto.SaveChangesAsync();
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _pendiente);
            contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-10));
            await contexto.SaveChangesAsync();
            contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(-1), _adminTce, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await NoLeeAsync("la Participación del Tenant TEC ya no está vigente");
        (await OcultasAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty();
        var fila = (await OcultasAsync(_tec.Id, _usuarioTec)).Should().ContainSingle().Which;
        await using (var tec = Contexto(_tec.Id, _usuarioTec))
        {
            var propia = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == asignada.Valor);
            fila.Should().Be(new AsignacionSinContratoVisibleTecDto(_tce.Id, asignada.Valor, "Ana Pérez", true, propia.AsignadaEnUtc));
        }
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(fila.AsignacionId, EstadoAsignacionTrabajadorContrato.Confirmada), default)))
            .EsExitoso.Should().BeTrue();
        (await OcultasAsync(_tec.Id, _usuarioTec)).Should().BeEmpty();

        await using (var contexto = Contexto(_tce.Id, _adminTce))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _pendiente);
            contrato.AnadirParticipacion(contrato.EmpresaContratistaId, _hoy, TratamientoRequisitosReingreso.Conservar, _adminTce, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }
        await LeeAsync([_deEmpresa], "la Participación vuelve a dar lectura de la Empresa, pero no de Ana");
        await using var tce = Contexto(_tce.Id, _usuarioTce);
        (await new LectorDocumentosInboundEnBase(tce).ArchivoAutorizadoAsync(_pendiente, _deAna)).Should().BeNull();
    }

    private Task<IReadOnlyList<AsignacionSinContratoVisibleTecDto>> OcultasAsync(Guid tenant, Guid usuario) =>
        EjecutarAsync(tenant, usuario, p => p.SinContratoVisible().Handle(new(), default));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Se_puede_retirar_con_Participacion_anulada_o_linea_Inbound_del_Tenant_TCE_caducada(bool anular)
    {
        var contratoId = _pendiente;
        if (anular)
        {
            await using var contexto = Contexto(_tce.Id, _adminTce);
            var propia = await contexto.Empresas.Where(e => e.EsPropia).Select(e => e.Id).SingleAsync();
            var contratista = await contexto.Empresas.Where(e => e.Cif == "B10380194").Select(e => e.Id).SingleAsync();
            var otra = Empresa.CrearComoContraparte("Otra Empresa contratista", "B10380236");
            contexto.Empresas.Add(otra);
            var futuro = ContratoAcceso.Crear(propia, _centro, contratista, _hoy.AddDays(10), null, null);
            futuro.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(futuro);
            await contexto.SaveChangesAsync();
            futuro.AnadirParticipacion(otra.Id, _hoy.AddDays(10));
            await contexto.SaveChangesAsync();
            contratoId = futuro.Id;
        }

        var asignada = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(contratoId, _centro, _ana), default));
        asignada.EsExitoso.Should().BeTrue();
        (await OcultasAsync(_tec.Id, _usuarioTec)).Should().BeEmpty("el contrato todavía es visible");

        if (anular)
        {
            await using var contexto = Contexto(_tce.Id, _adminTce);
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == contratoId);
            contrato.AnularParticipacion(contrato.EmpresaContratistaId, _adminTce, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }
        else
        {
            await using var contexto = Contexto(_tce.Id);
            var linea = await contexto.ProductosContratados.SingleAsync(p => p.TenantId == _tce.Id && p.Linea == LineaProductoContratado.Inbound);
            var ahora = DateTime.UtcNow;
            linea.Finalizar(ahora, ahora);
            await contexto.SaveChangesAsync();
        }

        (await OcultasAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty();
        var fila = (await OcultasAsync(_tec.Id, _usuarioTec)).Should().ContainSingle().Which;
        fila.AsignacionId.Should().Be(asignada.Valor);
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(fila.AsignacionId,
                EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default)))
            .EsExitoso.Should().BeTrue();
        (await OcultasAsync(_tec.Id, _usuarioTec)).Should().BeEmpty();
    }

    [Fact]
    public async Task Solo_por_Commands_confirmar_el_par_acepta_los_contratos_y_asignar_y_retirar_abren_y_cierran_la_lectura_del_Trabajador()
    {
        await NoLeeAsync("control: con consentimiento, pero los contratos esperan y el par no está confirmado (C3)");
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");

        var confirmado = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default));
        confirmado.Valor.Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 2),
            "confirmar el par acepta los dos contratos que esperaban");
        (await EstadoAsync(_pendiente)).Should().Be("Activo");
        (await EstadoAsync(_otroPendiente)).Should().Be("Activo");
        (await EstadoAsync(_conOtroTec)).Should().Be("PendienteDeConfirmar", "el contrato de OTRO_TEC no es del par de TEC");
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(1);
        (await AuditoriasAsync(_otroPendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(1);
        await LeeAsync([_deEmpresa], "C1, C2 y C3: la Empresa se lee; Ana no está asignada (C4)");

        var asignada = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default));
        asignada.EsExitoso.Should().BeTrue();
        await LeeAsync([_deEmpresa, _deAna], "Ana asignada al contrato y a su Centro (C4)");

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaAsignado.Codigo);

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(asignada.Valor, EstadoAsignacionTrabajadorContrato.Confirmada), default)))
            .EsExitoso.Should().BeTrue();
        await LeeAsync([_deEmpresa], "Ana retirada: sus Documentos dejan de leerse y la Empresa no");

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(asignada.Valor, EstadoAsignacionTrabajadorContrato.Confirmada), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaRetirada.Codigo);
    }

    /// <summary>
    /// Hallazgo 5 de Codex en la PR #483: el lote es todo o nada también en PostgreSQL. Con Ana ya asignada, una tanda [Bea, Ana]
    /// que no ve esa asignación llega al índice único (23505) y responde YaAsignado. La fila de Bea, insertada en la misma
    /// escritura, no queda: lo que se mide es la atomicidad de esa única escritura (el SAVEPOINT de EF dentro de la transacción
    /// del FOR SHARE), no el rollback de la transacción entera. Después, la tanda de Bea sola entra.
    /// </summary>
    [Fact]
    public async Task El_lote_que_choca_con_el_indice_unico_no_deja_ninguna_asignacion_y_otro_Tenant_TEC_no_asigna_en_lote()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue("control: el par confirmado acepta los contratos");
        Guid bea;
        await using (var contexto = Contexto(_tec.Id))
        {
            var empresa = await contexto.Empresas.Where(e => e.EsPropia).Select(e => e.Id).SingleAsync();
            var trabajadora = Trabajador.DeEmpresa(empresa, "Bea", "Soler", "00000005M");
            contexto.Trabajadores.Add(trabajadora);
            await contexto.SaveChangesAsync();
            bea = trabajadora.Id;
        }

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Lote().Handle(
            new AsignarTrabajadoresContratoAccesoCommand(_pendiente, _centro, [_ana]), default))).EsExitoso.Should().BeTrue();
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(1);

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Lote(new RepositorioQueNoVeLaVigente(new DecisionesTenantTecRepository(p.C))).Handle(
            new AsignarTrabajadoresContratoAccesoCommand(_pendiente, _centro, [bea, _ana]), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaAsignado.Codigo, "el índice único para el duplicado de Ana");
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(1, "la fila de Bea no quedó: la escritura es todo o nada");

        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Lote().Handle(
            new AsignarTrabajadoresContratoAccesoCommand(_pendiente, _centro, [_pau]), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo, "el contrato de TEC no es de OTRO_TEC");
        (await AsignacionesAsync(_otroTec.Id, _usuarioOtroTec)).Should().Be(0);

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Lote().Handle(
            new AsignarTrabajadoresContratoAccesoCommand(_pendiente, _centro, [bea]), default))).EsExitoso.Should().BeTrue();
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(2);
    }

    [Theory]
    [InlineData(DecisionContratoTec.Aceptar, "Activo")]
    [InlineData(DecisionContratoTec.Rechazar, "Rechazado")]
    public async Task El_Tenant_TEC_ve_y_decide_el_contrato_Pendiente_con_Participacion_futura(DecisionContratoTec decision, string estado)
    {
        Guid futuro;
        var inicio = _hoy.AddDays(10);
        await using (var contexto = Contexto(_tce.Id, _adminTce))
        {
            var propia = await contexto.Empresas.Where(e => e.EsPropia).Select(e => e.Id).SingleAsync();
            var contratista = await contexto.Empresas.Where(e => e.Cif == "B10380194").Select(e => e.Id).SingleAsync();
            var contrato = ContratoAcceso.Crear(propia, _centro, contratista, inicio, null, null, pendienteDeConfirmar: true);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
            futuro = contrato.Id;
        }

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var lista = await new LectorContratosVinculadosTecEnBase(contexto).ContratosVinculadosAsync();
            var pendiente = lista.Should().ContainSingle(c => c.ContratoAccesoId == futuro).Subject;
            pendiente.Estado.Should().Be("PendienteDeConfirmar");
            pendiente.FechaInicio.Should().Be(inicio);
        }

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            new DecidirContratoAccesoTecCommand(futuro, decision), default))).EsExitoso.Should().BeTrue();
        (await EstadoAsync(futuro)).Should().Be(estado);
        if (decision == DecisionContratoTec.Aceptar)
        {
            (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
                new AsignarTrabajadorContratoAccesoCommand(futuro, _centro, _ana), default))).EsExitoso.Should().BeTrue();
            (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(1);
        }
    }

    /// <summary>
    /// Hallazgo 1 de Codex en la PR #483 (CONTRATO de la coordinadora, 2026-12-10): el vínculo histórico del contrato no basta
    /// para asignar. <c>app_inbound_tec_participacion_asignable(p_contrato)</c> exige una Participación Activa del Tenant TEC y un contrato
    /// no terminal, sin mirar fechas. Antes de esa comprobación, ambos comandos buscan el contrato en la lista del
    /// Tenant TEC. Una Participación Anulada o con retirada efectiva ya no permite encontrarlo.
    /// </summary>
    [Fact]
    public async Task Solo_se_asigna_con_Participacion_Activa_del_Tenant_TEC_y_contrato_no_terminal_aunque_no_haya_empezado()
    {
        Guid retirada, anulada, finalizado, futuro;
        await using (var contexto = Contexto(_tce.Id, _adminTce))
        {
            var propia = await contexto.Empresas.Where(e => e.EsPropia).Select(e => e.Id).SingleAsync();
            var contratista = await contexto.Empresas.Where(e => e.Cif == "B10380194").Select(e => e.Id).SingleAsync();
            var otra = Empresa.CrearComoContraparte("Otra Empresa contratista del Cliente", "B10380236");
            contexto.Empresas.Add(otra);
            await contexto.SaveChangesAsync();

            ContratoAcceso Nuevo(DateOnly inicio)
            {
                var c = ContratoAcceso.Crear(propia, _centro, contratista, inicio, null, null);
                c.VincularTenantContratista(_tec.Id);
                contexto.ContratosAcceso.Add(c);
                return c;
            }

            var conRetirada = Nuevo(_hoy.AddDays(-10));
            var conAnulada = Nuevo(_hoy.AddDays(10));
            var conCierre = Nuevo(_hoy.AddDays(-10));
            var aunNoEmpieza = Nuevo(_hoy.AddDays(10));
            await contexto.SaveChangesAsync();

            conRetirada.AnadirParticipacion(otra.Id, _hoy.AddDays(-10));
            conAnulada.AnadirParticipacion(otra.Id, _hoy.AddDays(10));
            await contexto.SaveChangesAsync();
            conRetirada.RetirarParticipacion(contratista, _hoy, _adminTce, DateTime.UtcNow);
            conAnulada.AnularParticipacion(contratista, _adminTce, DateTime.UtcNow);
            conCierre.Finalizar(_hoy, _hoy);
            await contexto.SaveChangesAsync();
            (retirada, anulada, finalizado, futuro) = (conRetirada.Id, conAnulada.Id, conCierre.Id, aunNoEmpieza.Id);
        }

        var noEncontrado = DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo;
        foreach (var (contrato, motivo, error) in new[]
                 {
                     (retirada, "Participación retirada", noEncontrado),
                     (anulada, "Participación anulada", noEncontrado),
                     (finalizado, "contrato finalizado", DecisionesTenantTecErrores.ContratoNoAdmiteAsignaciones.Codigo),
                 })
        {
            (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
                new AsignarTrabajadorContratoAccesoCommand(contrato, _centro, _ana), default)))
                .Error.Codigo.Should().Be(error, $"singular, {motivo}");
            (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Lote().Handle(
                new AsignarTrabajadoresContratoAccesoCommand(contrato, _centro, [_ana]), default)))
                .Error.Codigo.Should().Be(error, $"lote, {motivo}");
        }
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(0);

        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Lote().Handle(
            new AsignarTrabajadoresContratoAccesoCommand(futuro, _centro, [_pau]), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo, "otro Tenant TEC no asigna en un contrato de TEC");
        var todos = new[] { futuro, retirada, anulada, finalizado, _pendiente, _otroPendiente };
        await using (var otro = Contexto(_otroTec.Id, _usuarioOtroTec))
            (await AsignablesDirectosAsync(otro, todos)).Should().BeEmpty(
                "la función, llamada directamente desde OTRO_TEC con los ids de TEC, no da ningún contrato de TEC");
        await using (var propio = Contexto(_tec.Id, _usuarioTec))
            (await AsignablesDirectosAsync(propio, todos)).Should().BeEquivalentTo([futuro, _pendiente, _otroPendiente],
                "control: a TEC le da solo los asignables, y como mucho una fila por contrato");

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_otroPendiente, _centro, _ana), default)))
            .EsExitoso.Should().BeTrue("un contrato Pendiente de confirmar admite asignaciones: quedan listas si se acepta");
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Lote().Handle(
            new AsignarTrabajadoresContratoAccesoCommand(futuro, _centro, [_ana]), default)))
            .EsExitoso.Should().BeTrue("un contrato aceptado que aún no ha empezado admite asignaciones");
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(2);
    }

    /// <summary>
    /// Ronda 2 de Codex en la PR #483: el bloqueo es real. El Command de asignar se detiene dentro de su transacción, justo
    /// después de app_inbound_tec_participacion_asignable(p_contrato) (que ya va tras el FOR SHARE de los Trabajadores). Desde otra
    /// conexión, con <c>lock_timeout</c> corto, dar de baja al Trabajador, retirar la Participación del Tenant TEC o cerrar el
    /// contrato tienen que esperar: 55P03. Son UPDATE sin cambio de valor, porque lo que se mide es el conflicto de bloqueo de
    /// fila, no los disparadores. Sin cualquiera de los tres FOR SHARE, su UPDATE entra y el test falla. Al terminar el
    /// Command, los tres UPDATE entran (control: era su transacción). Otro contrato del mismo Tenant TEC no se bloquea.
    /// </summary>
    [Fact]
    public async Task Mientras_asigna_nadie_da_de_baja_al_Trabajador_ni_retira_la_Participacion_ni_cierra_el_contrato()
    {
        var actualizaciones = new[]
        {
            ("Trabajador", """UPDATE public."Trabajadores" SET "EstaEliminado" = "EstaEliminado" WHERE "Id" = @id""", _ana),
            ("Participación", """UPDATE public."ParticipacionesContratoAcceso" SET "Estado" = "Estado" WHERE "ContratoAccesoId" = @id""", _pendiente),
            ("contrato", """UPDATE public."ContratosAcceso" SET "Estado" = "Estado" WHERE "Id" = @id""", _pendiente),
        };
        var esperas = new List<string>();

        var asignada = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar(trasBloquear: async () =>
        {
            foreach (var (que, sql, id) in actualizaciones)
            {
                var error = await FluentActions.Awaiting(() => ActualizarConLockTimeoutAsync(sql, id)).Should().ThrowAsync<PostgresException>(que);
                error.Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable, $"{que}: espera al FOR SHARE de la transacción de asignar");
                esperas.Add(que);
            }
            (await ActualizarConLockTimeoutAsync("""UPDATE public."ContratosAcceso" SET "Estado" = "Estado" WHERE "Id" = @id""", _otroPendiente))
                .Should().Be(1, "otro contrato del mismo Tenant TEC no queda bloqueado: solo el contrato de la asignación");
        }).Handle(new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default));

        asignada.EsExitoso.Should().BeTrue();
        esperas.Should().Equal("Trabajador", "Participación", "contrato");
        foreach (var (que, sql, id) in actualizaciones)
            (await ActualizarConLockTimeoutAsync(sql, id)).Should().BeGreaterThan(0, $"{que}: tras el COMMIT ya no hay bloqueo");
    }

    /// <summary>
    /// Ronda 3 de Codex en la PR #483: dos asignaciones del mismo Tenant TEC sobre el mismo contrato se serializan con el
    /// candado de app_inbound_tec_participacion_asignable(p_contrato), en vez de llegar las dos al guardado y arriesgar un
    /// interbloqueo (40P01) en el índice único. Con el Command detenido dentro de su transacción tras la función, la misma
    /// función llamada desde otra conexión del Tenant TEC con <c>lock_timeout</c> corto da 55P03 para ese contrato y responde
    /// sin esperar para otro. Sin el candado, la primera llamada entra (los FOR SHARE son compatibles) y el test falla. Desde
    /// otro Tenant TEC, la llamada sobre el mismo contrato no espera ni devuelve nada: un id ajeno no toma el candado.
    /// </summary>
    [Fact]
    public async Task Dos_asignaciones_al_mismo_contrato_se_esperan_y_a_otro_contrato_no()
    {
        var contrato = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar(trasBloquear: async () =>
        {
            var espera = ErrorDePostgres((await FluentActions.Awaiting(() => AsignableConLockTimeoutAsync(_pendiente))
                .Should().ThrowAsync<Exception>("el mismo contrato espera al candado de la asignación en curso")).Which);
            espera.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
            (await AsignableConLockTimeoutAsync(_otroPendiente)).Should().Equal([_otroPendiente],
                "otro contrato del mismo Tenant TEC no espera");
            (await AsignableConLockTimeoutAsync(_pendiente, _otroTec.Id, _usuarioOtroTec)).Should().BeEmpty(
                "otro Tenant TEC ni espera ni toma el candado de un contrato ajeno: no puede bloquear las asignaciones de TEC");
        }).Handle(new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default));

        contrato.EsExitoso.Should().BeTrue();
        (await AsignableConLockTimeoutAsync(_pendiente)).Should().Equal([_pendiente], "tras el COMMIT el candado se suelta");
    }

    /// <summary>
    /// El límite de Trabajadores impide asignar, no dar de alta (Chris, 2026-12-23): los propios cuentan contra el de la Empresa
    /// contratista y los de cada subcontratista, contra el suyo. Cuentan también las asignaciones sin confirmar.
    /// </summary>
    [Fact]
    public async Task Con_el_limite_lleno_no_se_asigna_y_cada_subcontratista_tiene_el_suyo()
    {
        await FijarLimitesAsync(_pendiente, porEmpresa: 1, porSubcontratista: 1);
        var (bea, deSub, otroDeSub, deOtraSub) = await CrearTrabajadoresConSubcontratistasAsync();
        await DeclararSubcontratistasAsync("B10380202", "B10380236");

        (await AsignarAsync(_ana)).EsExitoso.Should().BeTrue();
        var propio = await AsignarAsync(bea);
        propio.Error.Codigo.Should().Be("DecisionesTenantTec.LimiteAlcanzado");
        propio.Error.Mensaje.Should().Contain("límite de Trabajadores de tu empresa");

        (await AsignarAsync(deSub)).EsExitoso.Should().BeTrue("el límite de la subcontratista es otro");
        (await AsignarAsync(otroDeSub)).Error.Mensaje.Should().Contain("límite de Trabajadores de esa subcontratista");
        (await AsignarAsync(deOtraSub)).EsExitoso.Should().BeTrue("cada subcontratista cuenta aparte");
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(3, "lo que no cabe no se guarda");

        await FijarLimitesAsync(_pendiente, porEmpresa: 2, porSubcontratista: 1);
        (await AsignarAsync(bea)).EsExitoso.Should().BeTrue("ya hay una plaza");
    }

    /// <summary>
    /// Subcontratista es la que el Tenant TCE tiene en el contrato. La que solo existe en los datos del Tenant TEC gasta plazas
    /// de la Empresa contratista, y al entrar en el contrato pasa a tener las suyas.
    /// </summary>
    [Fact]
    public async Task Una_subcontratista_que_no_figura_en_el_contrato_cuenta_con_la_Empresa_contratista()
    {
        await FijarLimitesAsync(_pendiente, porEmpresa: 1, porSubcontratista: 1);
        var (_, deSub, _, deOtraSub) = await CrearTrabajadoresConSubcontratistasAsync();
        await DeclararSubcontratistasAsync("B10380236");

        (await AsignarAsync(_ana)).EsExitoso.Should().BeTrue();
        (await AsignarAsync(deSub)).Error.Mensaje.Should().Contain("límite de Trabajadores de tu empresa");
        (await AsignarAsync(deOtraSub)).EsExitoso.Should().BeTrue("esta sí figura en el contrato");

        await DeclararSubcontratistasAsync("B10380202");
        (await AsignarAsync(deSub)).EsExitoso.Should().BeTrue("ya figura en el contrato y tiene su plaza");
    }

    /// <summary>Lo que no se puede comprobar no se da por bueno: sin filas querría decir que caben.</summary>
    [Fact]
    public async Task El_limite_de_un_contrato_que_no_es_del_Tenant_TEC_no_se_responde()
    {
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        var lector = new LectorContratosVinculadosTecEnBase(contexto);

        (await lector.LimitesSuperadosAsync(_pendiente, [_ana])).Should().BeEmpty("control: el suyo sí se comprueba");
        var ajeno = () => lector.LimitesSuperadosAsync(_conOtroTec, [_ana]);
        (await ajeno.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("P0002");
    }

    [Fact]
    public async Task Un_lote_que_no_cabe_entero_no_asigna_a_nadie()
    {
        await FijarLimitesAsync(_pendiente, porEmpresa: 1, porSubcontratista: null);
        var (bea, _, _, _) = await CrearTrabajadoresConSubcontratistasAsync();

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Lote().Handle(
            new AsignarTrabajadoresContratoAccesoCommand(_pendiente, _centro, [_ana, bea]), default)))
            .Error.Codigo.Should().Be("DecisionesTenantTec.LimiteAlcanzado");
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(0);
    }

    /// <summary>
    /// Dos asignaciones a la vez para la última plaza: la segunda empieza con la primera dentro de su transacción, espera el
    /// candado del contrato y, al entrar, ya cuenta la primera. Sin el candado entrarían las dos.
    /// </summary>
    [Fact]
    public async Task Dos_asignaciones_a_la_vez_no_ocupan_la_misma_plaza()
    {
        await FijarLimitesAsync(_pendiente, porEmpresa: 1, porSubcontratista: null);
        var (bea, _, _, _) = await CrearTrabajadoresConSubcontratistasAsync();

        Task<CaeManager.Domain.Common.Result<Guid>>? segunda = null;
        var primera = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar(trasBloquear: async () =>
        {
            segunda = Task.Run(() => AsignarAsync(bea));
            (await Task.WhenAny(segunda, Task.Delay(TimeSpan.FromSeconds(2)))).Should().NotBeSameAs(segunda,
                "la segunda espera el candado del contrato");
        }).Handle(new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default));

        primera.EsExitoso.Should().BeTrue();
        (await segunda!).Error.Codigo.Should().Be("DecisionesTenantTec.LimiteAlcanzado");
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(1);
    }

    /// <summary>Un Trabajador eliminado deja libre su plaza: si otro la ocupa, no vuelve hasta que quede una.</summary>
    [Fact]
    public async Task Restaurar_un_Trabajador_no_supera_el_limite()
    {
        await FijarLimitesAsync(_pendiente, porEmpresa: 1, porSubcontratista: null);
        var (bea, _, _, _) = await CrearTrabajadoresConSubcontratistasAsync();
        (await AsignarAsync(_ana)).EsExitoso.Should().BeTrue();
        await using (var contexto = Contexto(_tec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _ana)).MarcarComoEliminado(_usuarioTec);
            await contexto.SaveChangesAsync();
        }
        (await AsignarAsync(bea)).EsExitoso.Should().BeTrue();

        var sinPlaza = (await RestaurarAsync()).Error;
        sinPlaza.Codigo.Should().Be("Trabajador.SinPlazaAlRestaurar");
        sinPlaza.Mensaje.Should().Contain("si el contrato está suspendido, antes tiene que reanudarlo");
        await using (var contexto = Contexto(_tec.Id))
            (await contexto.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == _ana)).EstaEliminado.Should().BeTrue();

        await FijarLimitesAsync(_pendiente, porEmpresa: 2, porSubcontratista: null);
        (await RestaurarAsync()).EsExitoso.Should().BeTrue();
    }

    /// <summary>
    /// El CIF decide contra qué límite cuentan los Trabajadores de una subcontratista: si con el nuevo no caben, no se cambia.
    /// </summary>
    [Fact]
    public async Task Cambiar_el_CIF_de_una_subcontratista_no_supera_el_limite()
    {
        const string cifNuevo = "B12345674";
        await FijarLimitesAsync(_pendiente, porEmpresa: 1, porSubcontratista: 1);
        var (_, deSub, _, _) = await CrearTrabajadoresConSubcontratistasAsync();
        await DeclararSubcontratistasAsync("B10380202");
        (await AsignarAsync(_ana)).EsExitoso.Should().BeTrue();
        (await AsignarAsync(deSub)).EsExitoso.Should().BeTrue("control: cuenta con su subcontratista");

        (await CambiarCifAsync(deSub, cifNuevo)).Error.Codigo.Should().Be("Empresa.CifSuperaLimite");
        (await CifAsync()).Should().Be("B10380202", "el rechazo deshace lo escrito");

        await FijarLimitesAsync(_pendiente, porEmpresa: 2, porSubcontratista: 1);
        (await CambiarCifAsync(deSub, cifNuevo)).EsExitoso.Should().BeTrue();
        (await CifAsync()).Should().Be(cifNuevo);

        async Task<string?> CifAsync()
        {
            await using var contexto = Contexto(_tec.Id);
            var id = await SubcontratistaAsync(contexto, deSub);
            return (await contexto.Empresas.SingleAsync(e => e.Id == id)).Cif;
        }
    }

    /// <summary>
    /// El Tenant propietario del contrato no ve los Trabajadores de la Empresa contratista: ahí no se cambia el CIF de una
    /// subcontratista activa mientras el contrato tenga algún límite. Sin límites, sí.
    /// </summary>
    [Fact]
    public async Task El_Tenant_propietario_no_cambia_el_CIF_de_una_subcontratista_de_un_contrato_con_limites()
    {
        const string cif = "B10380202";
        const string cifNuevo = "B12345674";
        await FijarLimitesAsync(_pendiente, porEmpresa: null, porSubcontratista: 1);
        await DeclararSubcontratistasAsync(cif);

        (await CambiarCifAsync()).Error.Codigo.Should().Be("Empresa.CifDeSubcontratistaConLimite");
        (await ExisteAsync(cif)).Should().BeTrue("no se escribe nada");

        await FijarLimitesAsync(_pendiente, porEmpresa: null, porSubcontratista: null);
        (await CambiarCifAsync()).EsExitoso.Should().BeTrue();
        (await ExisteAsync(cifNuevo)).Should().BeTrue();

        async Task<Result> CambiarCifAsync()
        {
            await using var contexto = Contexto(_tce.Id, _adminTce);
            var empresa = await contexto.Empresas.SingleAsync(e => e.Cif == cif);
            return await new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto)
                .EjecutarConContratosBloqueadosAsync(empresa.Id, async (_, ct) =>
                {
                    empresa.ActualizarComoSubcontrata(empresa.RazonSocial, cifNuevo);
                    await contexto.SaveChangesAsync(ct);
                    return Result.Exito();
                });
        }

        async Task<bool> ExisteAsync(string buscado)
        {
            await using var contexto = Contexto(_tce.Id, _adminTce);
            return await contexto.Empresas.AnyAsync(e => e.Cif == buscado);
        }
    }

    // ── Centro de baja ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Restaurar_y_volver_a_dar_de_baja_el_Centro_entre_lecturas_no_libera_una_plaza()
    {
        var (bea, _, _, _) = await CrearTrabajadoresConSubcontratistasAsync();
        (await AsignarAsync(_ana)).EsExitoso.Should().BeTrue();
        await using (var contexto = Contexto(_tec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _ana)).MarcarComoEliminado(_usuarioTec);
            await contexto.SaveChangesAsync();
        }
        (await AsignarAsync(bea)).EsExitoso.Should().BeTrue();
        await FijarLimitesAsync(_pendiente, 1, porSubcontratista: null);
        await DarDeBajaElCentroAsync();
        var cambios = new AlternarCentroEntreLecturas(RestaurarElCentroAsync, DarDeBajaElCentroAsync);

        var resultado = await RestaurarAsync(cambios);

        cambios.Cambios.Should().Be(2);
        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("Trabajador.SinPlazaAlRestaurar");
        await using var comprobacion = Contexto(_tec.Id);
        (await comprobacion.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == _ana)).EstaEliminado.Should().BeTrue();
    }

    /// <summary>Con el Centro de baja los asignados siguen contando: si no, el exceso aparecería al restaurarlo.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task Con_el_Centro_de_baja_restaurar_un_Trabajador_tampoco_supera_el_limite(int limite, bool cabe)
    {
        var (bea, _, _, _) = await CrearTrabajadoresConSubcontratistasAsync();
        (await AsignarAsync(_ana)).EsExitoso.Should().BeTrue();
        await using (var contexto = Contexto(_tec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _ana)).MarcarComoEliminado(_usuarioTec);
            await contexto.SaveChangesAsync();
        }
        (await AsignarAsync(bea)).EsExitoso.Should().BeTrue();
        await FijarLimitesAsync(_pendiente, limite, porSubcontratista: null);
        await DarDeBajaElCentroAsync();

        var resultado = await RestaurarAsync();

        resultado.EsExitoso.Should().Be(cabe);
        if (!cabe)
        {
            resultado.Error.Codigo.Should().Be("Trabajador.SinPlazaAlRestaurar");
            resultado.Error.Mensaje.Should().Contain("el Centro de ese contrato está de baja");
        }
        await using (var contexto = Contexto(_tec.Id))
            (await contexto.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == _ana)).EstaEliminado.Should().Be(!cabe);
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_cambiar_el_CIF_de_una_subcontratista_tampoco_supera_el_limite()
    {
        const string cifNuevo = "B12345674";
        await FijarLimitesAsync(_pendiente, porEmpresa: 1, porSubcontratista: 1);
        var (_, deSub, _, _) = await CrearTrabajadoresConSubcontratistasAsync();
        await DeclararSubcontratistasAsync("B10380202");
        (await AsignarAsync(_ana)).EsExitoso.Should().BeTrue();
        (await AsignarAsync(deSub)).EsExitoso.Should().BeTrue();
        await DarDeBajaElCentroAsync();

        var rechazo = (await CambiarCifAsync(deSub, cifNuevo)).Error;
        rechazo.Codigo.Should().Be("Empresa.CifSuperaLimite");
        rechazo.Mensaje.Should().Contain("el Centro de ese contrato está de baja");

        await FijarLimitesAsync(_pendiente, porEmpresa: 2, porSubcontratista: 1);
        (await CambiarCifAsync(deSub, cifNuevo)).EsExitoso.Should().BeTrue();
    }

    /// <summary>
    /// Contar el límite no reabre el contrato: con el Centro de baja, la base sigue negando asignar y proponer aunque se la llame
    /// sin pasar por la aplicación.
    /// </summary>
    [Fact]
    public async Task Con_el_Centro_de_baja_se_cuenta_el_limite_pero_ni_se_asigna_ni_se_propone()
    {
        var subcontratista = Empresa.CrearComoContraparte("Instalaciones", "B10380210");
        Guid propia;
        await using (var contexto = Contexto(_tec.Id))
        {
            contexto.Empresas.Add(subcontratista);
            await contexto.SaveChangesAsync();
            propia = (await contexto.Empresas.SingleAsync(e => e.EsPropia)).Id;
        }
        await EjecutarSqlAsync($"""UPDATE public."ContratosAcceso" SET "Estado" = 'Activo' WHERE "Id" = '{_pendiente}'""");
        await FijarLimitesAsync(_pendiente, porEmpresa: 1, porSubcontratista: null);
        await DarDeBajaElCentroAsync();

        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var lector = new LectorContratosVinculadosTecEnBase(tec);
        (await AsignablesDirectosAsync(tec, [_pendiente])).Should().BeEmpty();
        (await lector.PlazasDelContratoAsync(_pendiente)).Should().Be(PlazasDelContratoTec.CuentanConCentroDeBaja);
        (await lector.LimitesSuperadosAsync(_pendiente, [_ana])).Should().BeEmpty();
        (await AsignarAsync(_ana)).Error.Should().Be(DecisionesTenantTecErrores.ContratoNoAdmiteAsignaciones);
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(0);

        var propuesta = await ProponerDirectoAsync(propia, subcontratista.Id);
        await RestaurarElCentroAsync();
        var control = await ProponerDirectoAsync(propia, subcontratista.Id);
        propuesta.Should().Be("23514", "con el Centro de baja la base rechaza la propuesta");
        control.Should().BeNull("con el Centro restaurado la misma fila entra");
        (await lector.PlazasDelContratoAsync(_pendiente)).Should().Be(PlazasDelContratoTec.Cuentan);
        (await AsignarAsync(_ana)).EsExitoso.Should().BeTrue();
    }

    /// <summary>Lo que no tiene plazas que contar tampoco las tiene con el Centro de baja: preguntar por su límite fallaría.</summary>
    [Theory]
    [InlineData("finalizado")]
    [InlineData("retirada con efecto futuro")]
    [InlineData("de otro Tenant TEC")]
    public async Task Con_el_Centro_de_baja_no_cuentan_las_plazas_de_un_contrato_sin_ellas(string caso)
    {
        var contrato = caso == "de otro Tenant TEC" ? _conOtroTec : _pendiente;
        await EjecutarSqlAsync(caso switch
        {
            "finalizado" => $"""UPDATE public."ContratosAcceso" SET "Estado" = 'Finalizado', "FechaCierreReal" = '{_hoy:yyyy-MM-dd}' WHERE "Id" = '{_pendiente}'""",
            "retirada con efecto futuro" => $"""UPDATE public."ParticipacionesContratoAcceso" SET "Estado" = 'Retirada', "FechaRetirada" = '{_hoy.AddDays(5):yyyy-MM-dd}', "RetiradaPorUsuarioId" = '{_adminTce}', "RetiradaEnUtc" = now() WHERE "ContratoAccesoId" = '{_pendiente}'""",
            _ => "SELECT 1",
        });
        await DarDeBajaElCentroAsync();

        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var lector = new LectorContratosVinculadosTecEnBase(tec);
        (await tec.Database.SqlQuery<Guid>($"SELECT s.\"ContratoAccesoId\" AS \"Value\" FROM app_inbound_tec_estado_centros() s WHERE s.\"CentroEliminado\"").ToListAsync())
            .Contains(contrato).Should().Be(caso != "de otro Tenant TEC", "control: el contrato se consulta");
        (await lector.PlazasDelContratoAsync(contrato)).Should().Be(PlazasDelContratoTec.NoCuentan);
    }

    /// <summary>
    /// La baja que se confirma a mitad de una asignación no la rompe: queda por confirmar, como si se hubiera asignado justo antes,
    /// y ya no entra nadie más.
    /// </summary>
    [Fact]
    public async Task Una_baja_del_Centro_a_mitad_de_una_asignacion_no_la_deja_a_medias()
    {
        await FijarLimitesAsync(_pendiente, porEmpresa: 5, porSubcontratista: null);
        var (bea, _, _, _) = await CrearTrabajadoresConSubcontratistasAsync();

        var primera = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar(trasBloquear: DarDeBajaElCentroAsync)
            .Handle(new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default));

        primera.EsExitoso.Should().BeTrue();
        (await AsignarAsync(bea)).Error.Should().Be(DecisionesTenantTecErrores.ContratoNoAdmiteAsignaciones);
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        (await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync()).Estado
            .Should().Be(CaeManager.Domain.Inbound.ConsentimientoLectura.EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
    }

    /// <summary>La fila de una propuesta, sin pasar por la aplicación; el código de PostgreSQL si la base la rechaza.</summary>
    private async Task<string?> ProponerDirectoAsync(Guid propia, Guid subcontratista)
    {
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        try
        {
            await contexto.Database.ExecuteSqlAsync($"""
                INSERT INTO public."PropuestasSubcontratacionTec"
                       ("Id", "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId", "EmpresaPropiaId", "EmpresaPropuestaId",
                        "IdentificacionFiscal", "ContactoNombre", "ContactoCorreo", "FechaAltaSolicitada", "PropuestaPorUsuarioId", "PropuestaEnUtc")
                VALUES ({Guid.NewGuid()}, {_tec.Id}, {_tce.Id}, {_pendiente}, {_centro}, {propia}, {subcontratista},
                        'B10380210', 'Ana', 'ana@example.org', {_hoy.AddDays(1)}, {_usuarioTec}, now())
                """);
            return null;
        }
        catch (Exception excepcion)
        {
            return ErrorDePostgres(excepcion).SqlState;
        }
    }

    private Task DarDeBajaElCentroAsync() => EjecutarSqlAsync(
        $"""UPDATE public."Centros" SET "EstaEliminado" = true, "EliminadoEnUtc" = now() WHERE "Id" = '{_centro}'""");

    private Task RestaurarElCentroAsync() => EjecutarSqlAsync(
        $"""UPDATE public."Centros" SET "EstaEliminado" = false, "EliminadoEnUtc" = NULL WHERE "Id" = '{_centro}'""");

    private async Task EjecutarSqlAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        await comando.ExecuteNonQueryAsync();
    }

    private async Task<Result> RestaurarAsync(DbCommandInterceptor? consulta = null)
    {
        await using var contexto = Contexto(_tec.Id, _usuarioTec, consulta: consulta);
        return await new RestaurarTrabajadorCommandHandler(contexto, new TenantActualAmbiental { TenantId = _tec.Id },
            new AlcanceDatosServiceFalso(), new CatalogoTrabajadoresEmpresaRepository(contexto), contexto,
            new TransaccionDeComando(contexto), [new PlazasAlRestaurarTrabajador(contexto, new LectorContratosVinculadosTecEnBase(contexto))])
            .Handle(new RestaurarTrabajadorCommand(_ana), default);
    }

    private static async Task<Guid> SubcontratistaAsync(CaeManagerDbContext contexto, Guid trabajador) =>
        (await contexto.Trabajadores.SingleAsync(t => t.Id == trabajador)).EmpresaId!.Value;

    private async Task<Result> CambiarCifAsync(Guid trabajador, string cifNuevo)
    {
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        var id = await SubcontratistaAsync(contexto, trabajador);
        var empresa = await contexto.Empresas.SingleAsync(e => e.Id == id);
        return await new CaeManager.Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase(contexto)
            .EjecutarConContratosBloqueadosAsync(id, async (bloqueado, ct) =>
            {
                bloqueado.Should().BeFalse();
                empresa.ActualizarComoSubcontrata(empresa.RazonSocial, cifNuevo);
                await contexto.SaveChangesAsync(ct);
                return Result.Exito();
            });
    }

    private Task<CaeManager.Domain.Common.Result<Guid>> AsignarAsync(Guid trabajador) => EjecutarAsync(_tec.Id, _usuarioTec, p =>
        p.Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, trabajador), default));

    private async Task FijarLimitesAsync(Guid contrato, int? porEmpresa, int? porSubcontratista)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("""
            UPDATE public."ContratosAcceso"
               SET "CupoTrabajadores" = @empresa, "CupoTrabajadoresSubcontratista" = @sub,
                   "MotivoCupo" = CASE WHEN COALESCE(@empresa, @sub) IS NOT NULL THEN 'Aforo' END
             WHERE "Id" = @id
            """, conexion);
        comando.Parameters.Add(new NpgsqlParameter("empresa", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)porEmpresa ?? DBNull.Value });
        comando.Parameters.Add(new NpgsqlParameter("sub", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)porSubcontratista ?? DBNull.Value });
        comando.Parameters.AddWithValue("id", contrato);
        (await comando.ExecuteNonQueryAsync()).Should().Be(1);
    }

    /// <summary>El Tenant TCE pone en el contrato, como subcontratistas de la Empresa contratista, las de esos CIF.</summary>
    private async Task DeclararSubcontratistasAsync(params string[] cifs)
    {
        await using var contexto = Contexto(_tce.Id, _adminTce);
        var nuevas = cifs.Select(cif => Empresa.CrearComoContraparte($"Subcontratista {cif}", cif)).ToList();
        contexto.Empresas.AddRange(nuevas);
        await contexto.SaveChangesAsync();
        var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _pendiente);
        var padre = contrato.Participaciones.Single(p => p.EmpresaContratistaId == contrato.EmpresaContratistaId).Id;
        foreach (var nueva in nuevas)
            contrato.AnadirParticipacion(nueva.Id, _hoy, participacionPadreId: padre);
        await contexto.SaveChangesAsync();
    }

    private async Task<(Guid Bea, Guid DeSub, Guid OtroDeSub, Guid DeOtraSub)> CrearTrabajadoresConSubcontratistasAsync()
    {
        await using var contexto = Contexto(_tec.Id);
        var propia = (await contexto.Trabajadores.SingleAsync(t => t.Id == _ana)).EmpresaId!.Value;
        var sub = Empresa.CrearComoContraparte("Subcontratista uno", "B10380202");
        var otraSub = Empresa.CrearComoContraparte("Subcontratista dos", "B10380236");
        contexto.Empresas.AddRange(sub, otraSub);
        await contexto.SaveChangesAsync();
        Trabajador[] nuevos =
        [
            Trabajador.DeEmpresa(propia, "Bea", "Ruiz", "00000001R"), Trabajador.DeEmpresa(sub.Id, "Luis", "Gil", "00000002W"),
            Trabajador.DeEmpresa(sub.Id, "Eva", "Sanz", "00000003A"), Trabajador.DeEmpresa(otraSub.Id, "Pol", "Mas", "00000005M"),
        ];
        contexto.Trabajadores.AddRange(nuevos);
        await contexto.SaveChangesAsync();
        return (nuevos[0].Id, nuevos[1].Id, nuevos[2].Id, nuevos[3].Id);
    }

    [Fact]
    public async Task El_detalle_del_contrato_solo_da_Trabajadores_y_Empresas_empleadoras_del_Tenant_TEC()
    {
        var (_, luis, _, _) = await CrearTrabajadoresConSubcontratistasAsync();
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        var rechazada = await AsignarAsync(_ana);
        (await AsignarAsync(luis)).EsExitoso.Should().BeTrue();
        Guid empresaAjena;
        await using (var otro = Contexto(_otroTec.Id))
            empresaAjena = (await otro.Trabajadores.SingleAsync(t => t.Id == _pau)).EmpresaId!.Value;
        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await using var preparar = new NpgsqlCommand("""
                UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "Estado" = 'Rechazada', "DecididaEnUtc" = '2026-12-05 23:30+00' WHERE "Id" = @id;
                SET session_replication_role = replica;
                UPDATE public."Trabajadores" SET "EmpresaId" = @ajena WHERE "Nombre" = 'Pol';
                """, conexion);
            preparar.Parameters.AddWithValue("id", rechazada.Valor);
            preparar.Parameters.AddWithValue("ajena", empresaAjena);
            await preparar.ExecuteNonQueryAsync();
        }

        var propio = (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Detalle().Handle(new(_pendiente), default)))!;
        propio.Asignaciones.Select(a => (a.Nombre, a.Empresa, a.Documento, a.Rechazada, a.RechazadaEl)).Should().Equal(
            ("Luis", "Subcontratista uno", "****002W", false, null),
            ("Ana", "Empresa contratista", "****678Z", true, new DateOnly(2026, 12, 6)));
        propio.Trabajadores.Select(t => (t.Nombre, t.Empresa)).Should().BeEquivalentTo(new[]
        {
            ("Ana", "Empresa contratista"), ("Bea", "Empresa contratista"), ("Luis", "Subcontratista uno"),
            ("Eva", "Subcontratista uno"), ("Pol", string.Empty),
        }, "una Empresa de otro Tenant no da su razón social ni aunque el dato la señale");

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Detalle().Handle(new(_conOtroTec), default))).Should().BeNull();
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Detalle().Handle(new(_pendiente), default))).Should().BeNull();
        (await EjecutarAsync(_tce.Id, _adminTce, p => p.Detalle().Handle(new(_pendiente), default))).Should().BeNull();
        (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Detalle().Handle(new(_pendiente), default), Roles.GestorCae)).Should().BeNull();
        var otroDetalle = (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Detalle().Handle(new(_conOtroTec), default)))!;
        otroDetalle.Asignaciones.Should().BeEmpty();
        otroDetalle.Trabajadores.Select(t => (t.TrabajadorId, t.Empresa)).Should().Equal((_pau, "Otra Empresa contratista"));

        // Sin los filtros de EF: solo la RLS.
        var soloRls = await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, async p => (
            await p.C.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters().CountAsync(),
            await p.C.Trabajadores.IgnoreQueryFilters().Select(t => t.Id).ToListAsync(),
            await p.C.Empresas.IgnoreQueryFilters().Select(e => e.RazonSocial).ToListAsync()));
        soloRls.Item1.Should().Be(0);
        soloRls.Item2.Should().Equal(_pau);
        soloRls.Item3.Should().Equal("Otra Empresa contratista");
    }

    [Fact]
    public async Task Una_asignacion_Rechazada_por_el_Tenant_TCE_no_impide_volver_a_asignar_por_el_Command()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue("control: el par confirmado acepta el contrato");
        var primera = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default));
        primera.EsExitoso.Should().BeTrue();

        // El rechazo lo escribe la identidad propietaria, como el disparador admite: esta prueba mide la reasignación del
        // Tenant TEC, no la decisión del Tenant TCE, que prueba DecisionAsignacionesTceBajoRuntimeTests con su función.
        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await using var rechazar = new NpgsqlCommand(
                """UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "Estado" = 'Rechazada', "DecididaEnUtc" = now() WHERE "Id" = @id""",
                conexion);
            rechazar.Parameters.AddWithValue("id", primera.Valor);
            (await rechazar.ExecuteNonQueryAsync()).Should().Be(1);
        }

        var segunda = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default));
        segunda.EsExitoso.Should().BeTrue(
            "una Rechazada no ocupa el hueco: ni el repositorio la toma por vigente ni el índice UnaVigente la cuenta");
        segunda.Valor.Should().NotBe(primera.Valor, "volver a asignar es otra fila, que nace pendiente");
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(2);

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaAsignado.Codigo, "la nueva, pendiente, sí ocupa el hueco");
    }

    [Fact]
    public async Task El_detalle_tras_el_cierre_no_recupera_el_rechazo_anterior_a_la_confirmacion()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();

        var primera = await AsignarAsync(_ana);
        primera.EsExitoso.Should().BeTrue();
        (await EjecutarAsync(_tce.Id, _adminTce, p => new DecisorAsignacionTrabajadorTceEnBase(p.C)
            .DecidirAsync(_pendiente, primera.Valor, confirmar: false))).Should().Be(RespuestaDecisionAsignacion.Rechazada);
        var trasRechazo = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Detalle().Handle(new(_pendiente), default));
        var rechazo = trasRechazo!.Asignaciones.Should().ContainSingle().Which;
        rechazo.AsignacionId.Should().Be(primera.Valor);
        rechazo.Rechazada.Should().BeTrue();

        var segunda = await AsignarAsync(_ana);
        segunda.EsExitoso.Should().BeTrue();
        (await EjecutarAsync(_tce.Id, _adminTce, p => new DecisorAsignacionTrabajadorTceEnBase(p.C)
            .DecidirAsync(_pendiente, segunda.Valor, confirmar: true))).Should().Be(RespuestaDecisionAsignacion.Confirmada);
        var antes = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Detalle().Handle(new(_pendiente), default));
        var vigente = antes!.Asignaciones.Should().ContainSingle().Which;
        vigente.AsignacionId.Should().Be(segunda.Valor);
        vigente.Confirmada.Should().BeTrue();
        vigente.Rechazada.Should().BeFalse();

        var ayer = _hoy.AddDays(-1);
        await using (var tce = Contexto(_tce.Id, _adminTce))
        {
            var contrato = await tce.ContratosAcceso.SingleAsync(c => c.Id == _pendiente);
            contrato.Finalizar(ayer, _hoy);
            await tce.SaveChangesAsync();
        }

        // El disparador conserva ambas decisiones y solo acota la segunda. El detalle se abre tras el commit.
        await using (var tec = Contexto(_tec.Id, _usuarioTec))
        {
            var historial = await tec.AsignacionesTrabajadorContratoAcceso
                .Where(a => a.ContratoAccesoId == _pendiente && a.TrabajadorId == _ana)
                .ToDictionaryAsync(a => a.Id);
            historial[primera.Valor].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.Rechazada);
            historial[primera.Valor].FinPorCierre.Should().BeNull();
            historial[segunda.Valor].Estado.Should().Be(EstadoAsignacionTrabajadorContrato.Confirmada);
            historial[segunda.Valor].FinPorCierre.Should().Be(ayer);
        }

        var despues = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Detalle().Handle(new(_pendiente), default));
        despues.Should().NotBeNull();
        despues!.Estado.Should().Be("Finalizado");
        despues.PuedeAsignar.Should().BeFalse();
        despues.Asignaciones.Should().BeEmpty("la confirmación dejó de estar vigente y ya había sustituido al rechazo");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_asignacion_recupera_su_confirmacion_sin_repetirse(bool enLote)
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            Guid creada;
            await using (var lectura = Contexto(_tec.Id, _usuarioTec))
                creada = (await lectura.AsignacionesTrabajadorContratoAcceso.SingleAsync()).Id;
            (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Retirar().Handle(
                new RetirarTrabajadorContratoAccesoCommand(creada, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default)))
                .EsExitoso.Should().BeTrue();
        });

        var exito = enLote
            ? (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Lote().Handle(
                new AsignarTrabajadoresContratoAccesoCommand(_pendiente, _centro, [_ana]), default), interceptor: perdida)).EsExitoso
            : (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
                new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default), interceptor: perdida)).EsExitoso;

        exito.Should().BeTrue();
        perdida.IntercaladaTerminada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync()).EstaVigente.Should().BeFalse("la retirada posterior se conserva");
    }

    [Fact]
    public async Task La_confirmacion_del_Tenant_TCE_no_se_repite_sobre_un_rechazo_posterior()
    {
        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
            (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, false), default)))
                .EsExitoso.Should().BeTrue());

        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(
            new DecidirTenantTceCommand(_tce.Id, true), default), interceptor: perdida);

        resultado.EsExitoso.Should().BeTrue("la confirmación quedó guardada");
        perdida.IntercaladaTerminada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        (await contexto.ConfirmacionesTenantTce.CountAsync(c => c.TenantTceId == _tce.Id)).Should().Be(2);
        (await contexto.ConfirmacionesTenantTce.SingleAsync(c => c.TenantTceId == _tce.Id && c.SustituidaEnUtc == null))
            .Estado.Should().Be(EstadoConfirmacionTenantTce.Rechazado, "el rechazo posterior se conserva");
    }

    [Fact]
    public async Task Restaurar_un_Trabajador_no_se_repite_sobre_una_eliminacion_posterior()
    {
        await EliminarAsync();
        var perdida = new PerdidaDeRespuestaDelCommit(EliminarAsync);

        await using (var contexto = Contexto(_tec.Id, _usuarioTec, interceptor: perdida))
        {
            var resultado = await new RestaurarTrabajadorCommandHandler(contexto, new TenantActualAmbiental { TenantId = _tec.Id },
                new AlcanceDatosServiceFalso(), new CatalogoTrabajadoresEmpresaRepository(contexto), contexto,
                new TransaccionDeComando(contexto), []).Handle(new RestaurarTrabajadorCommand(_ana), default);

            resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        }

        perdida.IntercaladaTerminada.Should().BeTrue();
        perdida.IntentosDeConfirmacion.Should().Be(1);
        await using var lectura = Contexto(_tec.Id);
        (await lectura.Trabajadores.AnyAsync(t => t.Id == _ana)).Should().BeFalse("la eliminación posterior se conserva");

        async Task EliminarAsync()
        {
            await using var contexto = Contexto(_tec.Id);
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _ana)).MarcarComoEliminado(_usuarioTec);
            await contexto.SaveChangesAsync();
        }
    }

    // Mutación I05: volver a decidir tras el COMMIT y devolver ContratoNoPendiente.
    [Theory]
    [InlineData(DecisionContratoTec.Aceptar, ResultadoDecisionContratoTec.Aceptado, "Activo", RegistroAuditoria.AccionContratoAceptado)]
    [InlineData(DecisionContratoTec.Rechazar, ResultadoDecisionContratoTec.Rechazado, "Rechazado", RegistroAuditoria.AccionContratoRechazado)]
    public async Task La_decision_confirmada_recupera_su_resultado_si_se_pierde_la_respuesta(
        DecisionContratoTec decision, ResultadoDecisionContratoTec esperado, string estado, string accion)
    {
        var perdida = new PerdidaDeRespuestaDelCommit();
        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            new DecidirContratoAccesoTecCommand(_pendiente, decision), default), interceptor: perdida);

        perdida.Provocada.Should().BeTrue();
        resultado.Valor.Should().Be(esperado);
        (await EstadoAsync(_pendiente)).Should().Be(estado);
        (await AuditoriasAsync(_pendiente, accion)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_aceptacion_confirmada_en_el_ultimo_intento_recupera_el_exito(bool romperConexion)
    {
        var perdida = new PerdidaDeRespuestaDelCommit(fallarPrimerIntento: true, romperConexion: romperConexion);
        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default), interceptor: perdida);

        perdida.IntentosDeConfirmacion.Should().Be(2, "solo se concedió un reintento");
        perdida.Provocada.Should().BeTrue();
        perdida.ConexionRota.Should().Be(romperConexion);
        resultado.Valor.Should().Be(ResultadoDecisionContratoTec.Aceptado);
        (await EstadoAsync(_pendiente)).Should().Be("Activo");
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(1);
    }

    [Fact]
    public async Task Si_Npgsql_no_recibe_la_respuesta_del_COMMIT_EF_recupera_la_aceptacion_sin_repetirla()
    {
        await using var corte = new CorteDeRespuestaDelCommit(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, p =>
        {
            p.C.Database.SetConnectionString(corte.Cadena);
            return p.Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default);
        }, interceptor: corte);

        corte.RespuestaDescartada.Should().BeTrue();
        corte.FalloDeTransporte.Should().BeTrue();
        corte.CommitObservado.Should().BeFalse();
        corte.IntentosDeConfirmacion.Should().Be(1);
        resultado.EsExitoso.Should().BeTrue("la aceptación ya quedó confirmada en PostgreSQL");
        resultado.Valor.Should().Be(ResultadoDecisionContratoTec.Aceptado);
        (await EstadoAsync(_pendiente)).Should().Be("Activo");
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(1);
    }

    [Fact]
    public async Task Si_se_agota_el_reintento_consultando_el_XID_solo_se_repite_la_lectura()
    {
        var perdida = new PerdidaDeRespuestaDelCommit();
        var consulta = new ConsultaDelXid();
        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default),
            interceptor: perdida, consulta: consulta);

        consulta.Lecturas.Should().Be(2);
        perdida.IntentosDeConfirmacion.Should().Be(1);
        resultado.Valor.Should().Be(ResultadoDecisionContratoTec.Aceptado);
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(1);
    }

    [Fact]
    public async Task Un_XID_reutilizado_y_confirmado_sin_la_auditoria_propia_no_acredita_la_aceptacion()
    {
        // Simula lo observable tras perder el WAL de asignación. La consulta ve el xid8 de otra
        // aceptación idéntica confirmada. Solo cambia el Id de la auditoría, sin reiniciar PostgreSQL.
        var comando = new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar);
        var consulta = new ConsultaDelXid();
        var fallo = new AbortarAntesDeConfirmar(async () =>
        {
            consulta.XidAjeno = await EjecutarAsync(_tec.Id, _usuarioTec, async p =>
            {
                await using var otra = await p.C.Database.BeginTransactionAsync();
                var xid = await p.C.Database.SqlQuery<string>($"SELECT pg_catalog.pg_current_xact_id()::text AS \"Value\"").SingleAsync();
                (await p.Decidir().Handle(comando, default)).Valor.Should().Be(ResultadoDecisionContratoTec.Aceptado);
                await otra.CommitAsync();
                return xid;
            });
        });
        await FluentActions.Awaiting(() => EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            comando, default),
            interceptor: fallo, consulta: consulta)).Should().ThrowAsync<ConfirmacionDeComandoInciertaException>();

        fallo.Provocado.Should().BeTrue();
        consulta.XidAjeno.Should().NotBeNullOrEmpty();
        consulta.Lecturas.Should().BePositive();
        (await EstadoAsync(_pendiente)).Should().Be("Activo");
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(1);
    }

    // Mutación I05: dar por confirmado el resultado en memoria aunque la transacción se haya deshecho.
    [Fact]
    public async Task Una_aceptacion_abortada_no_se_atribuye_la_misma_decision_de_otra_llamada()
    {
        var comando = new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar);
        var fallo = new AbortarAntesDeConfirmar(async () =>
        {
            var otra = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(comando, default));
            otra.Valor.Should().Be(ResultadoDecisionContratoTec.Aceptado);
        });

        var resultado = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(comando, default), interceptor: fallo);

        fallo.Provocado.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoPendiente.Codigo);
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(1);
    }

    [Fact]
    public async Task Decidir_un_contrato_acepta_un_Pendiente_y_su_rechazo_es_final()
    {
        var aceptado = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default));
        aceptado.Valor.Should().Be(ResultadoDecisionContratoTec.Aceptado);
        (await EstadoAsync(_pendiente)).Should().Be("Activo");
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(1);
        (await AvisosDeVinculoAsync(_pendiente)).Should().Equal([_tce.Id],
            "la confirmación corre en el contexto del Tenant TEC, pero el recálculo es del Tenant TCE propietario del contrato");

        var rechazado = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            new DecidirContratoAccesoTecCommand(_otroPendiente, DecisionContratoTec.Rechazar), default));
        rechazado.Valor.Should().Be(ResultadoDecisionContratoTec.Rechazado);
        (await EstadoAsync(_otroPendiente)).Should().Be("Rechazado");
        (await AuditoriasAsync(_otroPendiente, RegistroAuditoria.AccionContratoRechazado)).Should().Be(1);

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            new DecidirContratoAccesoTecCommand(_otroPendiente, DecisionContratoTec.Aceptar), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoPendiente.Codigo, "el rechazo de un contrato es final");
        (await EstadoAsync(_otroPendiente)).Should().Be("Rechazado");
        (await AuditoriasAsync(_otroPendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(0);

        // Confirmar el par después no resucita el Rechazado: solo acepta lo que espera, y ya no espera ninguno.
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .Valor.Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 0));
        (await EstadoAsync(_otroPendiente)).Should().Be("Rechazado");
        await LeeAsync([_deEmpresa], "el contrato aceptado con el par confirmado da lectura");
    }

    [Fact]
    public async Task Rechazar_el_par_corta_la_lectura_y_confirmarlo_despues_la_devuelve()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        await LeeAsync([_deEmpresa], "control: par confirmado");

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, false), default)))
            .Valor.Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Rechazado, 0));
        await NoLeeAsync("el par rechazado cierra C3");
        (await EstadoAsync(_pendiente)).Should().Be("Activo", "rechazar el par no rechaza contratos");

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, false), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.YaDecidido.Codigo);

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .Valor.Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 0), "el rechazo del par se revierte");
        await LeeAsync([_deEmpresa], "el par vuelve a estar confirmado");

        var (total, vigentes) = await ConfirmacionesAsync(_tec.Id, _usuarioTec);
        (total, vigentes).Should().Be((3, 1), "cada decisión sustituye a la anterior y deja historia");
    }

    [Theory]
    [InlineData(PropiaActividadContrato.Si)]
    [InlineData(PropiaActividadContrato.No)]
    public async Task La_duda_bloquea_la_funcion_el_comando_y_la_confirmacion_del_par(PropiaActividadContrato respuesta)
    {
        async Task FijarAsync(PropiaActividadContrato valor)
        {
            await using var contexto = Contexto(_tce.Id, _adminTce);
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _pendiente);
            contrato.FijarCondiciones(new CondicionesContratoAcceso(null, valor, null, null, null, null));
            await contexto.SaveChangesAsync();
        }

        await FijarAsync(PropiaActividadContrato.NoLoSe);
        var aceptar = new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar);
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => new DecisorContratoAccesoTecEnBase(p.C).DecidirAsync(_pendiente, aceptar: true)))
            .Should().Be(ResultadoDecisionContratoTec.PropiaActividadPendiente);
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(aceptar, default)))
            .Error.Should().Be(DecisionesTenantTecErrores.PropiaActividadPendiente);
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .Valor.ContratosAceptados.Should().Be(1);
        (await EstadoAsync(_otroPendiente)).Should().Be("Activo");
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(0);

        await FijarAsync(respuesta);
        (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Decidir().Handle(aceptar, default), Roles.GestorCae))
            .EsExitoso.Should().BeFalse();
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(aceptar, default)))
            .Valor.Should().Be(ResultadoDecisionContratoTec.Aceptado);
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(1);
    }

    /// <summary>
    /// Regla n.º 2 (R1-05, Chris, 2026-12-10) en las dos capas: con el par rechazado, el Command no acepta un contrato suelto
    /// y, si se salta la aplicación, la función bajo el runtime tampoco (devuelve NULL y no escribe). Rechazar el contrato
    /// sigue valiendo, y al confirmar el par la misma función acepta el que espera, en la transacción de la confirmación.
    /// </summary>
    [Fact]
    public async Task Con_el_par_rechazado_ni_el_Command_ni_la_funcion_aceptan_un_contrato_suelto()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, false), default)))
            .Valor.Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Rechazado, 0));

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ConfirmaAntesAlCliente.Codigo);
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => new DecisorContratoAccesoTecEnBase(p.C).DecidirAsync(_pendiente, aceptar: true)))
            .Should().Be(ResultadoDecisionContratoTec.NadaQueDecidir, "la función repite la regla bajo cae_app_runtime");
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
        (await AuditoriasDeCualquieraAsync(RegistroAuditoria.AccionContratoAceptado)).Should().Be(0);

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(
            new DecidirContratoAccesoTecCommand(_otroPendiente, DecisionContratoTec.Rechazar), default)))
            .Valor.Should().Be(ResultadoDecisionContratoTec.Rechazado, "la regla solo impide aceptar");

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .Valor.Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 1),
                "confirmado el par, la función ve la confirmación nueva y acepta el que esperaba");
        (await EstadoAsync(_pendiente)).Should().Be("Activo");
    }

    /// <summary>
    /// El aviso de contrato nuevo bajo el runtime: cada Tenant TEC ve solo su par sin decidir y sus contratos que esperan;
    /// el Gestor CAE del Tenant TEC y el Administrador de otro Tenant que opera el Tenant TEC (B9-2) no lo reciben, y al
    /// confirmar el par el aviso desaparece sin tocar el de OTRO_TEC.
    /// </summary>
    [Fact]
    public async Task El_aviso_de_contrato_nuevo_es_del_par_sin_decidir_de_cada_Tenant_TEC_y_se_va_al_decidirlo()
    {
        var deTec = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default));
        deTec.Valor.Should().ContainSingle().Which.TenantTceId.Should().Be(_tce.Id);
        deTec.Valor[0].Contratos.Select(c => c.ContratoAccesoId).Should().BeEquivalentTo([_pendiente, _otroPendiente],
            "el contrato de OTRO_TEC no es del par de TEC");

        var deOtro = await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default));
        deOtro.Valor.Should().ContainSingle().Which.Contratos.Select(c => c.ContratoAccesoId).Should().Equal([_conOtroTec]);

        (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default), Roles.GestorCae))
            .Valor.Should().BeEmpty("un Gestor CAE del Tenant TEC no decide el par");
        (await EjecutarAsync(_tec.Id, _usuarioOtroTec, p => p.Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default),
                tenantDeLaSesion: _otroTec.Id))
            .Valor.Should().BeEmpty("quien opera el Tenant TEC desde otro Tenant no decide el par (B9-2)");

        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)))
            .Valor.Should().BeEmpty("el par ya está decidido y sus contratos ya no esperan");
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default)))
            .Valor.Should().ContainSingle("el par de OTRO_TEC sigue sin decidir");
    }

    [Fact]
    public async Task Desde_Inicio_solo_se_acepta_la_lista_del_Tenant_TEC_que_la_leyo_y_sin_revertir_un_rechazo()
    {
        var lectura = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default));
        var comando = new DecidirTenantTceCommand(_tce.Id, true) { AvisoVisto = lectura.Valor.Single() };
        var ajeno = await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Par().Handle(comando, default));
        ajeno.Error.Codigo.Should().Be(DecisionesTenantTecErrores.DecididoALaVez.Codigo);

        var rechazo = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, false), default));
        rechazo.EsExitoso.Should().BeTrue();
        var tardio = await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(comando, default));
        tardio.Error.Codigo.Should().Be(DecisionesTenantTecErrores.DecididoALaVez.Codigo);

        var otraLectura = await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Avisos().Handle(new ObtenerAvisosContratoNuevoQuery(), default));
        var otro = comando with { AvisoVisto = otraLectura.Valor.Single() };
        var confirmado = await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Par().Handle(otro, default));
        confirmado.Valor.ContratosAceptados.Should().Be(1);
    }

    [Fact]
    public async Task Otro_Tenant_TEC_no_decide_ni_asigna_ni_retira_por_el_Tenant_TEC()
    {
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default)))
            .EsExitoso.Should().BeTrue();
        var deAna = (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default))).Valor;

        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Decidir().Handle(new DecidirContratoAccesoTecCommand(_otroPendiente, DecisionContratoTec.Rechazar), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo, "el contrato no está vinculado con OTRO_TEC");
        (await EstadoAsync(_otroPendiente)).Should().Be("PendienteDeConfirmar");

        // OTRO_TEC confirma su propio par con TCE: acepta solo su contrato y no toca la decisión del par de TEC.
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .Valor.Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 1));
        (await EstadoAsync(_conOtroTec)).Should().Be("Activo");
        (await EstadoAsync(_otroPendiente)).Should().Be("PendienteDeConfirmar", "el contrato de TEC no se acepta con el par de OTRO_TEC");
        (await ConfirmacionesAsync(_tec.Id, _usuarioTec)).Should().Be((0, 0), "el par de TEC sigue sin decidir");

        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _pau), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo, "el contrato de TEC no es de OTRO_TEC");
        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_conOtroTec, _centro, _ana), default)))
            .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado.Codigo, "Ana es Trabajadora de TEC, no de OTRO_TEC");
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _pau), default)))
            .Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.TrabajadorNoEncontrado.Codigo, "ni TEC asigna al Trabajador de OTRO_TEC");

        (await EjecutarAsync(_otroTec.Id, _usuarioOtroTec, p => p.Retirar().Handle(
            new RetirarTrabajadorContratoAccesoCommand(deAna, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.AsignacionNoEncontrada.Codigo, "la asignación es de TEC");
        (await AsignacionVigenteAsync(deAna)).Should().BeTrue("OTRO_TEC no retira la asignación de TEC");
        (await AsignacionesAsync(_otroTec.Id, _usuarioOtroTec)).Should().Be(0, "OTRO_TEC no escribió ninguna asignación");

        await NoLeeAsync("nada de lo que hizo OTRO_TEC confirma el par de TEC");
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .EsExitoso.Should().BeTrue();
        await LeeAsync([_deEmpresa, _deAna], "control: con el par de TEC confirmado, la asignación de Ana sigue dando lectura");
    }

    [Fact]
    public async Task El_Administrador_del_Tenant_TCE_no_decide_su_propio_contrato_por_el_Command()
    {
        (await EjecutarAsync(_tce.Id, _adminTce, p => p.Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo,
                "un contrato del propio Tenant no está entre los vinculados como Tenant TEC");
        (await EjecutarAsync(_tce.Id, _adminTce, p => p.Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Rechazar), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo, "ni lo rechaza");
        (await EjecutarAsync(_tce.Id, _adminTce, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .Error.Codigo.Should().Be(ConsentimientoLecturaErrores.SinContratoVinculado.Codigo, "el Tenant TCE no se confirma a sí mismo");

        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(0);
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoRechazado)).Should().Be(0);
        await NoLeeAsync("el contrato sigue esperando al Tenant TEC");
    }

    [Fact]
    public async Task Un_Gestor_CAE_del_Tenant_TEC_recibe_el_error_de_autoridad_y_nada_cambia()
    {
        var deAna = (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default))).Valor;

        var errores = new List<Error>
        {
            (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default), Roles.GestorCae)).Error,
            (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Decidir().Handle(new DecidirContratoAccesoTecCommand(_otroPendiente, DecisionContratoTec.Rechazar), default), Roles.GestorCae)).Error,
            (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default), Roles.GestorCae)).Error,
            (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Asignar().Handle(
                new AsignarTrabajadorContratoAccesoCommand(_otroPendiente, _centro, _ana), default), Roles.GestorCae)).Error,
            (await EjecutarAsync(_tec.Id, _gestorTec, p => p.Retirar().Handle(
                new RetirarTrabajadorContratoAccesoCommand(deAna, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default),
                Roles.GestorCae)).Error,
        };

        errores.Should().AllSatisfy(e => e.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministrador.Codigo));
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
        (await EstadoAsync(_otroPendiente)).Should().Be("PendienteDeConfirmar", "un rechazo irreversible no lo hace un Gestor CAE");
        (await AuditoriasAsync(_pendiente, RegistroAuditoria.AccionContratoAceptado)).Should().Be(0);
        (await AuditoriasAsync(_otroPendiente, RegistroAuditoria.AccionContratoRechazado)).Should().Be(0);
        (await ConfirmacionesAsync(_tec.Id, _usuarioTec)).Should().Be((0, 0));
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(1, "solo la del Administrador");
        (await AsignacionVigenteAsync(deAna)).Should().BeTrue();
        await NoLeeAsync("nada de lo que intentó el Gestor CAE abre C3");
    }

    /// <summary>
    /// B9-2 con el predicado real de la cuenta (Chris, 2026-12-03): la sesión declara Administrador, pero la cuenta es la de
    /// un Gestor CAE del Tenant TEC, o es el Administrador de otro Tenant que opera el Tenant TEC. Application niega los
    /// cuatro Commands antes de escribir: tampoco rechazar el par, asignar o retirar, que la base no negaría por sí sola.
    /// </summary>
    [Fact]
    public async Task Sin_cuenta_Administrador_del_propio_Tenant_TEC_nadie_decide_asigna_ni_retira_aunque_la_sesion_lo_declare()
    {
        var deAna = (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default))).Valor;

        foreach (var (usuario, tenantDeLaSesion) in new (Guid, Guid?)[] { (_gestorTec, null), (_usuarioOtroTec, _otroTec.Id) })
        {
            var errores = new List<Error>
            {
                (await EjecutarAsync(_tec.Id, usuario, p => p.Decidir().Handle(new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default), tenantDeLaSesion: tenantDeLaSesion)).Error,
                (await EjecutarAsync(_tec.Id, usuario, p => p.Decidir().Handle(new DecidirContratoAccesoTecCommand(_otroPendiente, DecisionContratoTec.Rechazar), default), tenantDeLaSesion: tenantDeLaSesion)).Error,
                (await EjecutarAsync(_tec.Id, usuario, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default), tenantDeLaSesion: tenantDeLaSesion)).Error,
                (await EjecutarAsync(_tec.Id, usuario, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, false), default), tenantDeLaSesion: tenantDeLaSesion)).Error,
                (await EjecutarAsync(_tec.Id, usuario, p => p.Asignar().Handle(
                    new AsignarTrabajadorContratoAccesoCommand(_otroPendiente, _centro, _ana), default), tenantDeLaSesion: tenantDeLaSesion)).Error,
                (await EjecutarAsync(_tec.Id, usuario, p => p.Retirar().Handle(
                    new RetirarTrabajadorContratoAccesoCommand(deAna, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default),
                    tenantDeLaSesion: tenantDeLaSesion)).Error,
            };

            errores.Should().AllSatisfy(e => e.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo));
        }

        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
        (await EstadoAsync(_otroPendiente)).Should().Be("PendienteDeConfirmar");
        (await AuditoriasDeCualquieraAsync(RegistroAuditoria.AccionContratoAceptado)).Should().Be(0);
        (await AuditoriasDeCualquieraAsync(RegistroAuditoria.AccionContratoRechazado)).Should().Be(0);
        (await ConfirmacionesAsync(_tec.Id, _usuarioTec)).Should().Be((0, 0), "ni confirmar ni rechazar el par");
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(1, "solo la del Administrador con cuenta propia");
        (await AsignacionVigenteAsync(deAna)).Should().BeTrue();
        await NoLeeAsync("nada de lo negado abre C3");
    }

    /// <summary>
    /// La cuenta pierde el rol mientras se decide: la comprobación de antes de confirmar, con el predicado real de la cuenta, lo ve
    /// y no queda nada de lo ya escrito en la transacción.
    /// </summary>
    [Theory]
    [InlineData("asignar")]
    [InlineData("asignar en lote")]
    [InlineData("retirar")]
    [InlineData("confirmar el par")]
    [InlineData("rechazar el par")]
    [InlineData("aceptar un contrato")]
    [InlineData("rechazar un contrato")]
    public async Task Si_la_cuenta_pierde_el_rol_mientras_decide_no_queda_nada(string decision)
    {
        var deAna = (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Asignar().Handle(
            new AsignarTrabajadorContratoAccesoCommand(_pendiente, _centro, _ana), default))).Valor;
        async Task PerderElRolAsync()
        {
            await using var otra = Contexto(_tec.Id);
            (await otra.UserRoles.Where(r => r.UserId == _usuarioTec).ExecuteDeleteAsync()).Should().Be(1);
        }

        var error = await EjecutarAsync(_tec.Id, _usuarioTec, async p =>
        {
            p = p with { AntesDeLaSegundaComprobacion = PerderElRolAsync };
            return decision switch
            {
                "asignar" => (await p.Asignar().Handle(new AsignarTrabajadorContratoAccesoCommand(_otroPendiente, _centro, _ana), default)).Error,
                "asignar en lote" => (await p.Lote().Handle(
                    new AsignarTrabajadoresContratoAccesoCommand(_otroPendiente, _centro, [_ana]), default)).Error,
                "retirar" => (await p.Retirar().Handle(
                    new RetirarTrabajadorContratoAccesoCommand(deAna,
                        EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default)).Error,
                "aceptar un contrato" => (await p.Decidir().Handle(
                    new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Aceptar), default)).Error,
                "rechazar un contrato" => (await p.Decidir().Handle(
                    new DecidirContratoAccesoTecCommand(_pendiente, DecisionContratoTec.Rechazar), default)).Error,
                _ => (await p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, decision == "confirmar el par"), default)).Error,
            };
        });

        error.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo);
        (await AsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(1, "solo la de partida");
        (await AsignacionVigenteAsync(deAna)).Should().BeTrue();
        (await ConfirmacionesAsync(_tec.Id, _usuarioTec)).Should().Be((0, 0));
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
        (await EstadoAsync(_otroPendiente)).Should().Be("PendienteDeConfirmar");
        (await AuditoriasDeCualquieraAsync(RegistroAuditoria.AccionContratoAceptado)).Should().Be(0);
        (await AuditoriasDeCualquieraAsync(RegistroAuditoria.AccionContratoRechazado)).Should().Be(0);
    }

    /// <summary>
    /// «Todo o nada» contra la base real, y la base como segunda barrera de B9-2: si Application diera por buena una cuenta
    /// que no lo es (aquí, con un doble que siempre dice que sí), la cuenta sigue siendo la de un Gestor CAE y la función de
    /// decidir responde 42501 a mitad de la transacción. No queda la confirmación del par, ni un contrato aceptado, ni una
    /// fila de auditoría.
    /// </summary>
    [Fact]
    public async Task Si_la_base_deniega_a_mitad_de_confirmar_el_par_no_queda_ni_la_confirmacion_ni_un_contrato_aceptado()
    {
        (await EjecutarAsync(_tec.Id, _gestorTec, p => (p with { CuentasDeApplication = new CuentasQueDicenQueSi() }).Par().Handle(
                new DecidirTenantTceCommand(_tce.Id, true), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo);

        (await ConfirmacionesAsync(_tec.Id, _usuarioTec)).Should().Be((0, 0), "la confirmación del par se deshace con la transacción");
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
        (await EstadoAsync(_otroPendiente)).Should().Be("PendienteDeConfirmar");
        (await AuditoriasDeCualquieraAsync(RegistroAuditoria.AccionContratoAceptado)).Should().Be(0);

        (await EjecutarAsync(_tec.Id, _gestorTec, p => (p with { CuentasDeApplication = new CuentasQueDicenQueSi() }).Decidir().Handle(
            new DecidirContratoAccesoTecCommand(_otroPendiente, DecisionContratoTec.Rechazar), default)))
            .Error.Codigo.Should().Be(DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo);
        (await EstadoAsync(_otroPendiente)).Should().Be("PendienteDeConfirmar", "un rechazo irreversible exige cuenta de Administrador en la base");
        (await AuditoriasDeCualquieraAsync(RegistroAuditoria.AccionContratoRechazado)).Should().Be(0);
        await NoLeeAsync("nada de lo denegado abre C3");
    }

    /// <summary>
    /// «Sin fila de auditoría no hay cambio», contra la base real y con el Administrador de verdad: la auditoría falla
    /// después de que la función de la base ya cambió el contrato dentro de la transacción. El rechazo, que sería final,
    /// se deshace; y al confirmar el par, el primer contrato ya aceptado y auditado se deshace con el fallo del segundo.
    /// </summary>
    [Fact]
    public async Task Si_la_auditoria_falla_se_deshace_el_contrato_ya_decidido_y_la_confirmacion_del_par()
    {
        await FluentActions.Awaiting(() => EjecutarAsync(_tec.Id, _usuarioTec, p => (p with { FallaLaAuditoriaEnLaLlamada = 1 }).Decidir().Handle(
                new DecidirContratoAccesoTecCommand(_otroPendiente, DecisionContratoTec.Rechazar), default)))
            .Should().ThrowAsync<InvalidOperationException>();
        (await EstadoAsync(_otroPendiente)).Should().Be("PendienteDeConfirmar", "sin fila de auditoría el contrato no queda Rechazado para siempre");
        (await AuditoriasDeCualquieraAsync(RegistroAuditoria.AccionContratoRechazado)).Should().Be(0);

        await FluentActions.Awaiting(() => EjecutarAsync(_tec.Id, _usuarioTec, p => (p with { FallaLaAuditoriaEnLaLlamada = 2 }).Par().Handle(
                new DecidirTenantTceCommand(_tce.Id, true), default)))
            .Should().ThrowAsync<InvalidOperationException>();
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
        (await EstadoAsync(_otroPendiente)).Should().Be("PendienteDeConfirmar", "el contrato aceptado antes del fallo se deshace con él");
        (await AuditoriasDeCualquieraAsync(RegistroAuditoria.AccionContratoAceptado)).Should().Be(0);
        (await ConfirmacionesAsync(_tec.Id, _usuarioTec)).Should().Be((0, 0));
        await NoLeeAsync("nada de lo deshecho abre C3");

        // Control: sin el fallo, la misma decisión acepta los dos contratos.
        (await EjecutarAsync(_tec.Id, _usuarioTec, p => p.Par().Handle(new DecidirTenantTceCommand(_tce.Id, true), default)))
            .Valor.Should().Be(new DecisionTenantTceDto(EstadoConfirmacionTenantTce.Confirmado, 2));
    }

    // ── Andamiaje ─────────────────────────────────────────────────────────────────────

    /// <summary>Los handlers reales sobre el contexto del Tenant y el usuario de cada llamada.</summary>
    private sealed record Piezas(CaeManagerDbContext C, ICurrentUserService U, IActorAuditoria Actor, Guid Tenant)
    {
        /// <summary>Si tiene valor, la auditoría lanza en esa escritura (la primera es 1) y deja pasar las demás.</summary>
        public int? FallaLaAuditoriaEnLaLlamada { get; init; }

        /// <summary>Si tiene valor, sustituye al predicado real de la cuenta (B9-2) para probar la base como segunda barrera.</summary>
        public IAdministradorDelTenantPropietario? CuentasDeApplication { get; init; }

        /// <summary>Si tiene valor, se ejecuta justo antes de la segunda lectura real de la cuenta.</summary>
        public Func<Task>? AntesDeLaSegundaComprobacion { get; init; }

        public GestionarPropuestaSubcontratacionTecCommandHandler Proponer() =>
            new(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(), Cuentas(),
                new LectorContratosVinculadosTecEnBase(C), C, new PropuestasSubcontratacionTec(C),
                new TransaccionDeComando(C), C, C, TimeProvider.System);

        public ObtenerPropuestasSubcontratacionTecQueryHandler Propuestas() =>
            new(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(), Cuentas(),
                new PropuestasSubcontratacionTec(C));

        public DecidirContratoAccesoTecCommandHandler Decidir() =>
            new(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(), Cuentas(),
                new LectorContratosVinculadosTecEnBase(C), new DecisionesTenantTecRepository(C), new DecisorContratoAccesoTecEnBase(C),
                Auditoria(), new TransaccionDeComando(C));

        public DecidirTenantTceCommandHandler Par() =>
            new(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(), Cuentas(),
                new LectorContratosVinculadosTecEnBase(C), new DecisionesTenantTecRepository(C), new DecisorContratoAccesoTecEnBase(C),
                Auditoria(), new TransaccionDeComando(C), C, C, TimeProvider.System, C);

        public ObtenerAvisosContratoNuevoQueryHandler Avisos() =>
            new(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(), Cuentas(),
                new LectorContratosVinculadosTecEnBase(C), C, TimeProvider.System);

        /// <param name="trasBloquear">Si tiene valor, se ejecuta dentro de la transacción del Command, justo después de comprobar
        /// si el contrato admite asignaciones (y por tanto después de todos los FOR SHARE).</param>
        public AsignarTrabajadorContratoAccesoCommandHandler Asignar(Func<Task>? trasBloquear = null) =>
            new(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(), Cuentas(),
                trasBloquear is null ? new LectorContratosVinculadosTecEnBase(C) : new LectorQueSeDetiene(new LectorContratosVinculadosTecEnBase(C), trasBloquear),
                C, new DecisionesTenantTecRepository(C), C, C,
                new BloqueoTrabajadoresAsignablesEnBase(C), TimeProvider.System);

        /// <param name="repositorio">Por defecto, el real; un envoltorio para llegar al índice único sin carrera de verdad.</param>
        public AsignarTrabajadoresContratoAccesoCommandHandler Lote(IDecisionesTenantTecRepository? repositorio = null) =>
            new(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(), Cuentas(),
                new LectorContratosVinculadosTecEnBase(C), C, repositorio ?? new DecisionesTenantTecRepository(C), C, C,
                new BloqueoTrabajadoresAsignablesEnBase(C), TimeProvider.System);

        public MediatR.IRequestHandler<ObtenerAsignacionesSinContratoVisibleTecQuery, IReadOnlyList<AsignacionSinContratoVisibleTecDto>> SinContratoVisible() =>
            new ObtenerAsignacionesContratoTecQueryHandler(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(),
                Cuentas(), new LectorContratosVinculadosTecEnBase(C), C, C, C);

        public ObtenerAsignacionesContratoTecQueryHandler Detalle() =>
            new(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(),
                Cuentas(), new LectorContratosVinculadosTecEnBase(C), C, C, C);

        public RetirarTrabajadorContratoAccesoCommandHandler Retirar() =>
            new(new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, U, TenantActual(), Cuentas(),
                new DecisionesTenantTecRepository(C), new TransaccionDeComando(C), C, C, TimeProvider.System);

        public DarConsentimientoLecturaCommandHandler Dar() =>
            new(new ConsentimientoLecturaRepository(C), U, TimeProvider.System, C, new PuertaQuePermite(), new SinSesionPrivilegiada(), Actor, C,
                TenantActual(), Cuentas(), C, new TransaccionDeComando(C), C,
                new DisponibilidadAutorizacionUnica("Development", () => "true", () => null));

        private TenantActualAmbiental TenantActual() => new() { TenantId = Tenant };

        /// <summary>El predicado real de cuenta Administrador del propio Tenant (B9-2), leído en Identity bajo la misma conexión.</summary>
        private IAdministradorDelTenantPropietario Cuentas() => CuentasDeApplication
            ?? (AntesDeLaSegundaComprobacion is { } antes ? new CuentasQueCambian(CuentasReales(), antes) : CuentasReales());

        private AdministradorDelTenantPropietarioEnBase CuentasReales() => new(
            new UserManager<ApplicationUser>(
                new AlmacenUsuarios(C, TenantActual()), Options.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(), [], [],
                new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<ApplicationUser>>.Instance));

        private IRegistroAccesoDatoSensibleRepository Auditoria()
        {
            var real = new RegistroAccesoDatoSensibleRepository(C, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance);
            return FallaLaAuditoriaEnLaLlamada is { } llamada ? new AuditoriaQueFalla(real, llamada) : real;
        }
    }

    private sealed class AuditoriaQueFalla(IRegistroAccesoDatoSensibleRepository real, int llamadaQueFalla) : IRegistroAccesoDatoSensibleRepository
    {
        private int _llamadas;

        public Task GuardarAsync(RegistroAuditoria registro, CancellationToken cancellationToken = default) =>
            ++_llamadas == llamadaQueFalla
                ? throw new InvalidOperationException("Auditoría caída (simulada).")
                : real.GuardarAsync(registro, cancellationToken);
    }

    /// <summary>
    /// El repositorio real, pero sin ver la asignación vigente: el lote llega a guardar un duplicado y es el índice único filtrado
    /// el que lo para (23505), como en una carrera entre dos asignaciones del mismo Trabajador.
    /// </summary>
    private sealed class RepositorioQueNoVeLaVigente(IDecisionesTenantTecRepository real) : IDecisionesTenantTecRepository
    {
        public Task<ConfirmacionTenantTce?> ObtenerConfirmacionVigenteAsync(Guid tenantTceId, CancellationToken cancellationToken = default) =>
            real.ObtenerConfirmacionVigenteAsync(tenantTceId, cancellationToken);

        public void AgregarConfirmacion(ConfirmacionTenantTce confirmacion) => real.AgregarConfirmacion(confirmacion);

        public Task<AsignacionTrabajadorContratoAcceso?> ObtenerAsignacionVigenteAsync(
            Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken = default) =>
            Task.FromResult<AsignacionTrabajadorContratoAcceso?>(null);

        public Task<AsignacionTrabajadorContratoAcceso?> ObtenerAsignacionPorIdAsync(Guid asignacionId, CancellationToken cancellationToken = default) =>
            real.ObtenerAsignacionPorIdAsync(asignacionId, cancellationToken);

        public Task<AsignacionTrabajadorContratoAcceso?> ReleerParaRetirarAsync(
            AsignacionTrabajadorContratoAcceso asignacion, CancellationToken cancellationToken = default) =>
            real.ReleerParaRetirarAsync(asignacion, cancellationToken);

        public void AgregarAsignacion(AsignacionTrabajadorContratoAcceso asignacion) => real.AgregarAsignacion(asignacion);

        public Task BloquearAsignacionParaRetirarAsync(Guid contratoAccesoId, Guid trabajadorId, CancellationToken cancellationToken = default) =>
            real.BloquearAsignacionParaRetirarAsync(contratoAccesoId, trabajadorId, cancellationToken);
    }

    /// <summary>El lector real, que se detiene en <paramref name="trasBloquear"/> después de comprobar si el contrato admite asignaciones.</summary>
    private sealed class LectorQueSeDetiene(ILectorContratosVinculadosTec real, Func<Task> trasBloquear) : ILectorContratosVinculadosTec
    {
        public Task<IReadOnlyList<ContratoVinculadoTecDto>> ContratosVinculadosAsync(CancellationToken cancellationToken = default) =>
            real.ContratosVinculadosAsync(cancellationToken);

        public Task<IReadOnlySet<Guid>> ContratosConParticipacionVigenteAsync(CancellationToken cancellationToken = default) =>
            real.ContratosConParticipacionVigenteAsync(cancellationToken);

        public Task<IReadOnlyList<LimiteTrabajadoresSuperado>> LimitesSuperadosAsync(
            Guid contratoAccesoId, IReadOnlyCollection<Guid> trabajadorIds, CancellationToken cancellationToken = default) =>
            real.LimitesSuperadosAsync(contratoAccesoId, trabajadorIds, cancellationToken);

        public async Task<bool> ContratoAdmiteAsignacionesAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default)
        {
            var admite = await real.ContratoAdmiteAsignacionesAsync(contratoAccesoId, cancellationToken);
            await trasBloquear();
            return admite;
        }

        public Task<PlazasDelContratoTec> PlazasDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
            real.PlazasDelContratoAsync(contratoAccesoId, cancellationToken);
    }

    /// <summary>Llama a la función directamente, contrato a contrato, con el contexto firmado del <paramref name="contexto"/>.</summary>
    private static async Task<List<Guid>> AsignablesDirectosAsync(CaeManagerDbContext contexto, IEnumerable<Guid> contratos)
    {
        var resultado = new List<Guid>();
        foreach (var contrato in contratos)
            resultado.AddRange(await contexto.Database.SqlQueryRaw<Guid>(
                "SELECT \"ContratoAccesoId\" AS \"Value\" FROM public.app_inbound_tec_participacion_asignable({0})", contrato).ToListAsync());
        return resultado;
    }

    /// <summary>La función, como el Administrador del Tenant TEC bajo cae_app_runtime, en su propia transacción con
    /// lock_timeout de 300 ms. Va por EF: un 55P03 llega envuelto (ver <see cref="ErrorDePostgres"/>).</summary>
    private async Task<List<Guid>> AsignableConLockTimeoutAsync(Guid contrato, Guid? tenant = null, Guid? usuario = null)
    {
        await using var contexto = Contexto(tenant ?? _tec.Id, usuario ?? _usuarioTec);
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        await contexto.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '300ms'");
        var filas = await contexto.Database.SqlQueryRaw<Guid>(
            "SELECT \"ContratoAccesoId\" AS \"Value\" FROM public.app_inbound_tec_participacion_asignable({0})", contrato).ToListAsync();
        await transaccion.RollbackAsync();
        return filas;
    }

    /// <summary>
    /// La PostgresException de la cadena. Por EF, Npgsql trata 55P03 como transitorio y la estrategia de ejecución la envuelve
    /// en una InvalidOperationException; por NpgsqlCommand directo llega tal cual.
    /// </summary>
    private static PostgresException ErrorDePostgres(Exception excepcion)
    {
        for (var actual = excepcion; actual is not null; actual = actual.InnerException)
        {
            if (actual is PostgresException postgres)
                return postgres;
        }

        throw new InvalidOperationException($"Se esperaba una PostgresException en la cadena y llegó: {excepcion}");
    }

    /// <summary>Un UPDATE de la identidad propietaria en su propia transacción, con lock_timeout de 300 ms; devuelve las filas.</summary>
    private async Task<int> ActualizarConLockTimeoutAsync(string sql, Guid id)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await using (var espera = new NpgsqlCommand("SET LOCAL lock_timeout = '300ms'", conexion, transaccion))
            await espera.ExecuteNonQueryAsync();
        await using var comando = new NpgsqlCommand(sql, conexion, transaccion);
        comando.Parameters.AddWithValue("id", id);
        var filas = await comando.ExecuteNonQueryAsync();
        await transaccion.RollbackAsync();
        return filas;
    }

    /// <summary>El predicado real, con un cambio de otra conexión justo antes de la segunda lectura.</summary>
    private sealed class CuentasQueCambian(IAdministradorDelTenantPropietario reales, Func<Task> antesDeLaSegunda) : IAdministradorDelTenantPropietario
    {
        private int _veces;

        public async Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default)
        {
            if (++_veces == 2)
                await antesDeLaSegunda();
            return await reales.EsAdministradorEnBaseAsync(usuarioId, tenantId, cancellationToken);
        }
    }

    /// <summary>Application siempre dice que la cuenta es Administrador del Tenant: deja a la base como única barrera.</summary>
    private sealed class CuentasQueDicenQueSi : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class AlternarCentroEntreLecturas(Func<Task> restaurar, Func<Task> darDeBaja) : DbCommandInterceptor
    {
        public int Cambios { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (Cambios == 0 && command.CommandText.Contains("app_inbound_tec_participacion_asignable", StringComparison.Ordinal))
            {
                await restaurar();
                Cambios++;
            }
            else if (Cambios == 1 && command.CommandText.Contains("OcupaPlazas", StringComparison.Ordinal))
            {
                await darDeBaja();
                Cambios++;
            }
            return result;
        }
    }

    private sealed class ConsultaDelXid : DbCommandInterceptor
    {
        public int Lecturas { get; private set; }
        public string? XidAjeno { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_catalog.pg_xact_status", StringComparison.Ordinal))
            {
                Lecturas++;
                if (XidAjeno is not null)
                    command.Parameters[0].Value = XidAjeno;
                else if (Lecturas == 1)
                    throw new TimeoutException("Se perdió la primera consulta del estado.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class AbortarAntesDeConfirmar(Func<Task> despuesDeAbortar) : DbTransactionInterceptor
    {
        public bool Provocado { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Provocado) return result;
            Provocado = true;
            await transaction.RollbackAsync(cancellationToken);
            await despuesDeAbortar();
            throw new TimeoutException("Se perdió la conexión antes de confirmar.");
        }
    }

    /// <param name="tenantDeLaSesion">El Tenant de origen que declara la sesión; por defecto, el Tenant activo.</param>
    private async Task<TResultado> EjecutarAsync<TResultado>(
        Guid tenant, Guid usuario, Func<Piezas, Task<TResultado>> accion, string rol = Roles.Administrador,
        Guid? tenantDeLaSesion = null, DbTransactionInterceptor? interceptor = null, ConsultaDelXid? consulta = null)
    {
        await using var contexto = Contexto(tenant, usuario, rol, tenantDeLaSesion, interceptor, consulta);
        return await accion(new Piezas(
            contexto, Usuario(tenantDeLaSesion ?? tenant, usuario, rol), new ActorFijo(ActorAuditoria.Normal(usuario)), tenant));
    }

    private async Task LeeAsync(Guid[] esperados, string motivo)
    {
        // Lo que el Command asignó nace pendiente: se lee tras la confirmación del Tenant TCE (C4).
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id);
        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        (await lector.DocumentosAutorizadosAsync(_pendiente)).Select(d => d.DocumentoId).Should().BeEquivalentTo(esperados, motivo);
        (await lector.ArchivoAutorizadoAsync(_pendiente, _deEmpresa)).Should().NotBeNull(motivo);
    }

    private async Task NoLeeAsync(string motivo)
    {
        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        (await lector.DocumentosAutorizadosAsync(_pendiente)).Should().BeEmpty(motivo);
        (await lector.ArchivoAutorizadoAsync(_pendiente, _deEmpresa)).Should().BeNull(motivo);
        (await lector.ArchivoAutorizadoAsync(_pendiente, _deAna)).Should().BeNull(motivo);
        (await lector.AutorizacionDelContratoAsync(_pendiente)).Should().BeNull(motivo);
    }

    private async Task<string> EstadoAsync(Guid contrato)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("""SELECT "Estado" FROM public."ContratosAcceso" WHERE "Id" = @id""", conexion);
        comando.Parameters.AddWithValue("id", contrato);
        return (string)(await comando.ExecuteScalarAsync())!;
    }

    /// <summary>Tenants propietarios de los avisos de recálculo que publicó el vínculo efectivo, leídos sin RLS.</summary>
    private async Task<List<Guid>> AvisosDeVinculoAsync(Guid contrato)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            SELECT "TenantId" FROM public."EventosBandejaSalida"
            WHERE "AgregadoId" = @id AND "Tipo" = 'Inbound.RecalcularCumplimiento'
            """, conexion);
        comando.Parameters.AddWithValue("id", contrato);
        await using var lector = await comando.ExecuteReaderAsync();
        var tenants = new List<Guid>();
        while (await lector.ReadAsync())
            tenants.Add(lector.GetGuid(0));
        return tenants;
    }

    /// <summary>Filas de auditoría de una decisión sobre el contrato, en el Tenant TEC y con su Administrador como Actor real.</summary>
    private async Task<int> AuditoriasAsync(Guid contrato, string accion)
    {
        await using var contexto = Contexto(_tec.Id);
        return await contexto.RegistrosAuditoria.CountAsync(r =>
            r.EntidadId == contrato && r.Accion == accion && r.TenantId == _tec.Id && r.ActorRealUsuarioId == _usuarioTec);
    }

    private async Task<int> AuditoriasDeCualquieraAsync(string accion)
    {
        await using var contexto = Contexto(_tec.Id);
        return await contexto.RegistrosAuditoria.CountAsync(r => r.Accion == accion);
    }

    private async Task<(int Total, int Vigentes)> ConfirmacionesAsync(Guid tenant, Guid usuario)
    {
        await using var contexto = Contexto(tenant, usuario);
        var filas = await contexto.ConfirmacionesTenantTce.Where(c => c.TenantTceId == _tce.Id).ToListAsync();
        return (filas.Count, filas.Count(c => c.SustituidaEnUtc == null));
    }

    private async Task<int> AsignacionesAsync(Guid tenant, Guid usuario)
    {
        await using var contexto = Contexto(tenant, usuario);
        return await contexto.AsignacionesTrabajadorContratoAcceso.CountAsync();
    }

    private async Task<bool> AsignacionVigenteAsync(Guid asignacion)
    {
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        return (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == asignacion)).EstaVigente;
    }

    private static ICurrentUserService Usuario(Guid tenant, Guid usuario, string rol) =>
        new CurrentUserServiceFalso(usuario, rol, tenantOrigenId: tenant);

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

    // Sin usuario: identidad propietaria (siembra y comprobaciones). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, string rol = Roles.Administrador,
        Guid? tenantDeLaSesion = null, DbTransactionInterceptor? interceptor = null, DbCommandInterceptor? consulta = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? Usuario(tenantDeLaSesion ?? tenantId, id, rol) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n =>
            {
                n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (interceptor is not null) n.EnableRetryOnFailure(1);
            });
        if (interceptor is not null) opciones.AddInterceptors(interceptor);
        // La recuperación de una confirmación usa de testigo la fila de auditoría, como en la aplicación.
        if (interceptor is PerdidaDeRespuestaDelCommit && usuario is { } actor)
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(actor))));
        if (consulta is not null) opciones.AddInterceptors(consulta);
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>La capacidad ParticipanteTec la prueban <c>DecisionesTenantTecHandlersTests</c>; aquí se prueba la base.</summary>
    private sealed class PuertaQuePermite : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    /// <summary>Sin Sesión Privilegiada: su negación la prueban <c>DecisionesTenantTecHandlersTests</c>.</summary>
    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    /// <summary>El Actor real es el propio usuario, sin impersonación.</summary>
    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
