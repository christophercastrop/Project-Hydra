using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.AsignarTrabajadoresAutorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.ConcederAutorizacionLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.RetirarTrabajadorAutorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.RevocarAutorizacionLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.Comercial;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RestablecerLecturaTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RevocarLecturaTenantTce;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CancelarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EliminarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ControlAcceso.Commands.AsignarCentrosControlAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;
using CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio;
using CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarPlantillaRequisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarRequisitoPlantilla;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using FluentAssertions.Execution;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public class RespuestasSinAutorizacionInboundTests : IAsyncLifetime
{
    private readonly InboundDemoSeederFixture _datos = new();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private EscenarioInbound _escenario = null!;
    private Guid _activo, _usuario, _otroTenant, _administradorTce;
    private ContratoAcceso _contrato = null!;
    private AsignacionTrabajadorContratoAcceso _asignacion = null!;
    private Guid _consentimientoAjeno;
    private AutorizacionLecturaDocumental _autorizacion = null!;
    private Documento _documento = null!;
    private DocumentoInformacionCentro _informacion = null!;
    private CredencialAcceso _credencial = null!;
    private EvidenciaInbound _evidencia = null!;
    private PlantillaRequisitos _plantilla = null!;
    private RequisitoPlantilla _requisito = null!;
    private EquivalenciaDocumental _equivalencia = null!;
    private ExcepcionRequisito _excepcion = null!;
    private ActividadContrato _actividad = null!;
    private AjusteRequisitoContrato _ajuste = null!;
    private RevocacionLecturaTenantTce _revocacionAjena = null!;
    private static readonly byte[] Pdf = "%PDF-1.4"u8.ToArray();

    // Quien envía la publicación retiene el PDF con su propia reserva del presupuesto de memoria. Los casos se rechazan antes
    // de que el handler la amplíe; se desecha al terminar.
    private readonly PresupuestoMemoriaDocumentos _presupuesto =
        new(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
    private ReservaMemoriaDocumentos _reservaGuardado = null!;

    private static readonly AtributosRequisito Atributos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
        DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
    private static readonly ValoresModificadosRequisito Cambio = new(null, null, null, BloqueaAcceso: false);

    public async Task InitializeAsync()
    {
        await _datos.InitializeAsync();
        _escenario = new EscenarioInbound(_datos);
        await using var control = _escenario.Propietario();
        _activo = await control.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantSomontano).Select(t => t.Id).SingleAsync();
        _usuario = await control.Users.IgnoreQueryFilters().Where(u => u.Email == InboundDemoSeeder.EmailUsuarioSomontano)
            .Select(u => u.Id).SingleAsync();
        _otroTenant = await control.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantRibera).Select(t => t.Id).SingleAsync();
        _contrato = await control.ContratosAcceso.IgnoreQueryFilters().Include(c => c.Participaciones)
            .SingleAsync(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo);
        _asignacion = await control.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters()
            .FirstAsync(a => a.ContratoAccesoId == _contrato.Id && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada);
        // Moncayo ya tiene consentimiento y asignaciones confirmadas. Los comandos de la autorización
        // anterior (M1) necesitan además una fila real del Tenant TEC, ajena a Somontano.
        await using (var moncayo = _escenario.Propietario(_asignacion.TenantId))
        {
            _consentimientoAjeno = await moncayo.ConsentimientosLecturaDocumental
                .Where(c => c.RevocadoEnUtc == null).Select(c => c.Id).SingleAsync();
            var anterior = AutorizacionLecturaDocumental.Conceder(_contrato.TenantId, _contrato.Id, true,
                _hoy, null, _asignacion.AsignadaPorUsuarioId, DateTime.UtcNow);
            moncayo.AutorizacionesLecturaDocumental.Add(anterior);
            moncayo.AutorizacionesLecturaTrabajadores.Add(anterior.AsignarTrabajador(_asignacion.TrabajadorId));
            await moncayo.SaveChangesAsync();
        }
        _autorizacion = await control.AutorizacionesLecturaDocumental.IgnoreQueryFilters().SingleAsync(a => a.ContratoAccesoId == _contrato.Id);
        _documento = await control.Documentos.IgnoreQueryFilters()
            .FirstAsync(d => d.TenantId == _asignacion.TenantId && d.TrabajadorId == _asignacion.TrabajadorId && d.ArchivoUrl != null);

        // Somontano ya participa como Tenant TEC. La línea propia permite llegar también
        // a los handlers del Tenant TCE sin que los rechace la puerta comercial.
        var ahora = DateTime.UtcNow;
        await using var activo = _escenario.Propietario(_activo);
        activo.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_SomontanoPrueba",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, ahora.AddDays(-10), ahora));
        await activo.SaveChangesAsync();

        await using var db = _escenario.Propietario(_contrato.TenantId);
        var autor = _administradorTce = await db.Users.Where(u => u.Email == InboundDemoSeeder.EmailAdministradorTce)
            .Select(u => u.Id).SingleAsync();
        var actividad = new ActividadCatalogo("prueba-equivalencia", "Mantenimiento de equipos");
        var tipo = new TipoDocumento("Formación de mantenimiento", null, false, 1, AmbitoAplicacion.Trabajador);
        var certificado = new TipoDocumento("Certificado de mantenimiento", null, false, 2, AmbitoAplicacion.Trabajador);
        var respaldo = new TipoDocumento("Respaldo de la excepción", null, false, 3, AmbitoAplicacion.Empresa);
        db.CatalogoActividades.Add(actividad);
        db.TiposDocumento.AddRange(tipo, certificado, respaldo);
        await db.SaveChangesAsync();

        _plantilla = PlantillaRequisitos.ParaActividad(actividad);
        _requisito = _plantilla.AnadirRequisito(tipo, null, Atributos);
        db.PlantillasRequisitos.Add(_plantilla);
        var documentoRespaldo = Documento.DeEmpresa(_contrato.ClienteEmpresarialId, respaldo.Id, _hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
        db.Documentos.Add(documentoRespaldo);
        _actividad = ActividadContrato.Anadir(_contrato.Id, actividad, autor);
        db.ActividadesContrato.Add(_actividad);
        _informacion = DocumentoInformacionCentro.Publicar(_contrato.CentroId, "Normas del centro", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Leido, new($"{_contrato.TenantId:N}/normas.pdf", "Normas.pdf", new string('a', 64)), autor, ahora, _hoy);
        db.DocumentosInformacionCentro.Add(_informacion);
        _credencial = CredencialAcceso.Emitir(new(_asignacion.TenantId, _asignacion.TrabajadorId, "Ana Pérez", "12345678Z"), autor, ahora, null);
        db.CredencialesAcceso.Add(_credencial);
        await db.SaveChangesAsync();

        _equivalencia = EquivalenciaDocumental.Crear(certificado, _requisito);
        db.EquivalenciasDocumentales.Add(_equivalencia);
        _excepcion = ExcepcionRequisito.Marcar(_contrato.Id, _requisito, null, "Visita puntual", "Ana Ruiz", "Directora",
            documentoRespaldo.Id, autor, _hoy, null, _hoy);
        db.ExcepcionesRequisito.Add(_excepcion);
        _ajuste = AjusteRequisitoContrato.Modificar(_contrato.Id, _requisito, tipo, Cambio, "Visita puntual", autor, _hoy, null, _hoy);
        db.AjustesRequisitoContrato.Add(_ajuste);
        _evidencia = EvidenciaInbound.Registrar(new(_contrato.Id, _asignacion.TenantId, _documento.Id, _contrato.Id), tipo.Id,
            new(_asignacion.TrabajadorId, "Ana Pérez", "12345678Z"), _documento.FechaEmision, _documento.FechaVencimiento, false, null,
            new($"{_contrato.TenantId:N}/copia.pdf", new string('b', 64)), autor, ahora);
        db.EvidenciasInbound.Add(_evidencia);
        db.RegistrosAcceso.Add(RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            new(_contrato.CentroId, _contrato.Id, _contrato.EmpresaContratistaId, _contrato.Participaciones.Single().Id),
            new(_credencial.Id, _asignacion.TenantId, _asignacion.TrabajadorId, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, ahora, ahora, autor, null, Guid.NewGuid()));
        await db.SaveChangesAsync();

        // Una revocación vigente de otro Tenant TEC (Ribera) para el mismo Tenant TCE: el identificador ajeno de
        // RestablecerLecturaTenantTce. No toca el gate de lectura de Moncayo, que solo mira las revocaciones de Moncayo.
        await using var ribera = _escenario.Propietario(_otroTenant);
        var usuarioRibera = await ribera.Users.IgnoreQueryFilters().Where(u => u.Email == InboundDemoSeeder.EmailUsuarioRibera)
            .Select(u => u.Id).SingleAsync();
        _revocacionAjena = RevocacionLecturaTenantTce.Revocar(_contrato.TenantId, usuarioRibera, ahora);
        ribera.RevocacionesLecturaTenantTce.Add(_revocacionAjena);
        await ribera.SaveChangesAsync();

        _presupuesto.TryReservar(Pdf.Length, out _reservaGuardado).Should().BeTrue();
    }

    public Task DisposeAsync()
    {
        _reservaGuardado.Dispose();
        return _datos.DisposeAsync();
    }

    private CurrentUserServiceFalso Administrador() => new(_usuario, Roles.Administrador, _activo, papel: PapelActivo.TenantDeOrigen);

    [Fact]
    public async Task Las_funciones_ordinarias_no_distinguen_el_identificador_ajeno_del_inexistente()
    {
        await using var db = _escenario.Runtime(new TenantActualAmbiental { TenantId = _activo }, Administrador());
        await db.Database.OpenConnectionAsync();
        var conexion = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var identidad = new NpgsqlCommand(
            "SELECT current_user = 'cae_app_runtime' AND public.app_ctx_tenant_id() = @tenant AND public.app_ctx_usuario_id() = @usuario", conexion);
        identidad.Parameters.AddWithValue("tenant", _activo);
        identidad.Parameters.AddWithValue("usuario", _usuario);
        (await identidad.ExecuteScalarAsync()).Should().Be(true);
        // La lectura de asignaciones es la _v2 con testigo (la v1 pierde el EXECUTE del runtime). El testigo es real y se
        // reserva antes del recuento: lo confirma el Tenant TCE propietario del contrato, así que la _v2 lo tiene que
        // descartar por ser de otro Tenant lector y otro usuario, no por inexistente.
        var testigo = await ReservarAsignacionesComoTceAsync();
        await using var propietario = new NpgsqlConnection(_escenario.Cadena);
        await propietario.OpenAsync();
        await using var recuentos = PrepararRecuentos(propietario);
        var antes = await ContarAsync(recuentos);
        antes.Should().NotBeEmpty("control positivo: el recuento ve las filas sembradas");

        async Task ComprobarAsync(Guid ajeno, string sql, object? esperado = null)
        {
            using var comprobaciones = new AssertionScope(sql);
            foreach (var id in new[] { ajeno, Guid.NewGuid() })
            {
                await using var comando = new NpgsqlCommand(sql, conexion);
                comando.Parameters.AddWithValue("id", id);
                comando.Parameters.AddWithValue("documento", _documento.Id);
                comando.Parameters.AddWithValue("archivo", _documento.ArchivoUrl!);
                comando.Parameters.AddWithValue("tec", _asignacion.TenantId);
                comando.Parameters.AddWithValue("centro", _contrato.CentroId);
                comando.Parameters.AddWithValue("asignacion", _asignacion.Id);
                comando.Parameters.AddWithValue("version", _contrato.Version);
                comando.Parameters.AddWithValue("desde", _hoy.AddDays(-1));
                comando.Parameters.AddWithValue("hasta", _hoy.AddDays(1));
                comando.Parameters.AddWithValue("testigo", testigo);
                // ExecuteScalar distingue cero filas (null) de una fila con NULL (DBNull).
                (await comando.ExecuteScalarAsync()).Should().Be(esperado, "identificador {0}", id);
                (await ContarAsync(recuentos)).Should().Equal(antes, "identificador {0}", id);
            }
        }

        // La _v2 va la primera, mientras el testigo tiene menos de 30 s.
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_tce_asignaciones_del_contrato_v2(@id, @testigo)");
        await using (var consumida = new NpgsqlCommand(
            """SELECT "ConsumidaEnUtc" IS NULL FROM public."AccesosLecturaInbound" WHERE "Id" = @testigo""", propietario))
        {
            consumida.Parameters.AddWithValue("testigo", testigo);
            (await consumida.ExecuteScalarAsync()).Should().Be(true, "la _v2 no consume el testigo ajeno");
        }
        // Control positivo: el mismo testigo seguía valiendo, así que el cero de arriba no viene de un testigo caducado. Leer
        // lo consume y cambia el recuento, que se vuelve a tomar.
        (await LeerAsignacionesComoTceAsync(testigo)).Should().BeGreaterThan(0,
            "control: con el Tenant TCE que lo reservó, el testigo todavía da filas");
        antes = await ContarAsync(recuentos);

        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_autorizacion_del_contrato(@id)");
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_documentos_autorizados(@id)");
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_archivo_autorizado(@id, @documento)");
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_bloquear_fechas_documento(@id, @documento, @archivo)");
        await ComprobarAsync(_asignacion.TrabajadorId, "SELECT 1 FROM public.app_inbound_tce_asignaciones_confirmadas(@tec, @centro, @id)");
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_tenant_tec_elegible_para_contrato(@id)", false);
        // app_operacion_inbound_amparada no va aquí: con una Asignación de Operación interna devuelve false para cualquier
        // llamante, así que el caso no podría fallar. Su frontera de Tenant la prueba FuncionAmparoInboundBajoRuntimeTests.
        await ComprobarAsync(_informacion.VersionVigente.Id, "SELECT 1 FROM public.app_inbound_tec_archivo_informacion_centro(@id)");

        // Los listados no reciben un identificador. Se comprueba su resultado por la clave que exponen.
        await ComprobarAsync(_contrato.Id, """SELECT 1 FROM public.app_inbound_tec_contratos_vinculados() WHERE "ContratoAccesoId" = @id""");
        await ComprobarAsync(_contrato.Id, """SELECT 1 FROM public.app_inbound_tec_participacion_vigente() WHERE "ContratoAccesoId" = @id""");
        await ComprobarAsync(_contrato.Id, """SELECT 1 FROM public.app_inbound_tec_requerimientos() WHERE "ContratoAccesoId" = @id""");
        await ComprobarAsync(_contrato.Id, """SELECT 1 FROM public.app_inbound_tec_veredictos() WHERE "ContratoAccesoId" = @id""");
        await ComprobarAsync(_credencial.Id, """SELECT 1 FROM public.app_inbound_tec_credenciales() WHERE "CredencialId" = @id""");
        await ComprobarAsync(_contrato.CentroId, """SELECT 1 FROM public.app_inbound_tec_ingresos(@desde, @hasta) WHERE "CentroId" = @id""");
        await ComprobarAsync(_informacion.VersionVigente.Id, """SELECT 1 FROM public.app_inbound_tec_informacion_centro() WHERE "VersionId" = @id""");

        // También se llama directamente a las funciones de decisión que el handler puede descartar antes de llegar al SQL.
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_tec_decidir_contrato(@id, true)", DBNull.Value);
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_tce_decidir_asignacion(@id, @asignacion, true, false)", "NoEncontrada");
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_vincular_contrato_por_cif(@id, @version)", "SinCoincidencia");
        await ComprobarAsync(_documento.Id, "SELECT 1 FROM public.app_inbound_senalar('DocumentoSubido', @id)", 1);
    }

    private CaeManagerDbContext RuntimeComoAdministradorTce() =>
        _escenario.Runtime(new TenantActualAmbiental { TenantId = _contrato.TenantId },
            new CurrentUserServiceFalso(_administradorTce, Roles.Administrador, _contrato.TenantId));

    private async Task<int> LeerAsignacionesComoTceAsync(Guid testigo)
    {
        await using var db = RuntimeComoAdministradorTce();
        return (await db.Database.SqlQueryRaw<Guid>(
            """SELECT "AsignacionId" AS "Value" FROM public.app_inbound_tce_asignaciones_del_contrato_v2(@contrato, @testigo)""",
            new NpgsqlParameter("contrato", _contrato.Id), new NpgsqlParameter("testigo", testigo)).ToListAsync()).Count;
    }

    // En autocommit, como el lector: la reserva queda confirmada antes de que la _v2 la mire.
    private async Task<Guid> ReservarAsignacionesComoTceAsync()
    {
        await using var db = RuntimeComoAdministradorTce();
        var testigo = (await db.Database.SqlQueryRaw<string>(
            """SELECT public.app_inbound_reservar_lectura('Asignaciones', @contrato, NULL)::text AS "Value" """,
            new NpgsqlParameter("contrato", _contrato.Id)).ToListAsync()).Single();
        testigo.Should().NotBeNull("control: el Tenant TCE propietario del contrato pasa el gate de la reserva");
        return Guid.Parse(testigo!);
    }

    private sealed record Caso(Guid Ajeno, Func<Guid, object> Crear);

    [Fact]
    public async Task Los_comandos_por_identificador_devuelven_el_mismo_error_sin_escribir()
    {
        var veredictoAjeno = await SembrarVeredictoAjenoAsync();
        await using var servicios = ComponerAplicacion();
        await using var propietario = new NpgsqlConnection(_escenario.Cadena);
        await propietario.OpenAsync();
        await using var recuentos = PrepararRecuentos(propietario);
        var antes = await ContarAsync(recuentos);
        antes.Should().NotBeEmpty("control positivo: el recuento ve las filas sembradas");
        var casos = Casos(veredictoAjeno).ToArray();
        casos.Select(c => c.Crear(c.Ajeno).GetType()).Should().OnlyHaveUniqueItems().And.HaveCount(55);

        async Task<(string Codigo, string Mensaje, TimeSpan? ReintentarTras)> EjecutarAsync(object comando)
        {
            await using var ambito = servicios.CreateAsyncScope();
            var respuesta = await ambito.ServiceProvider.GetRequiredService<ISender>().Send(comando);
            var resultado = respuesta.Should().BeAssignableTo<Result>().Which;
            resultado.EsFallido.Should().BeTrue();
            (await ContarAsync(recuentos)).Should().Equal(antes);
            return (resultado.Error.Codigo, resultado.Error.Mensaje, resultado.Error.ReintentarTras);
        }

        foreach (var caso in casos)
        {
            var ajeno = caso.Crear(caso.Ajeno);
            using var comprobaciones = new AssertionScope(ajeno.GetType().Name);
            var error = await EjecutarAsync(ajeno);
            error.Should().Be(await EjecutarAsync(caso.Crear(Guid.NewGuid())));
            // Un rechazo previo a la búsqueda que no depende del identificador también daría la misma respuesta a los
            // dos: la puerta de línea, la capacidad, el papel y la concurrencia optimista se excluyen por su código. Un
            // validador no llega aquí, porque ValidationBehavior lanza en vez de devolver un Result.
            error.Codigo.Should().NotBe(ErroresPuertaLineaInbound.SinLineaInbound.Codigo)
                .And.NotBe(AutorizacionInboundErrores.SinCapacidad.Codigo).And.NotContain("SoloAdministrador")
                .And.NotContain("Concurren");
        }
    }

    private async Task<Guid> SembrarVeredictoAjenoAsync()
    {
        // Otro original para no duplicar el par de la evidencia. El disparador comprueba al autor del contexto firmado.
        await using var moncayo = _escenario.Propietario(_asignacion.TenantId);
        var otro = await moncayo.Documentos.FirstAsync(d =>
            d.TrabajadorId == _asignacion.TrabajadorId && d.Id != _documento.Id && d.ArchivoUrl != null);
        await using var tce = RuntimeComoAdministradorTce();
        await tce.Database.OpenConnectionAsync();
        var veredicto = VeredictoInbound.Validar(new(_contrato.Id, _asignacion.TenantId, otro.Id, new string('c', 64),
            _requisito.TipoDocumentoId, otro.FechaEmision, otro.FechaVencimiento),
            ViaVeredictoInbound.Manual, _administradorTce, DateTime.UtcNow);
        tce.VeredictosInbound.Add(veredicto);
        await tce.SaveChangesAsync();
        return veredicto.Id;
    }

    private IEnumerable<Caso> Casos(Guid veredictoAjeno)
    {
        var c = _contrato;
        var participacion = c.Participaciones.Single().Id;
        var trabajador = _asignacion.TrabajadorId;
        var tipo = _requisito.TipoDocumentoId;
        var fechas = new FechasDocumentoVistas(_documento.FechaEmision, _documento.FechaVencimiento);
        var respaldo = _excepcion.DocumentoRespaldoId;
        var version = _plantilla.Version;

        yield return new(c.CentroId, id => new CrearContratoAccesoCommand(c.ClienteEmpresarialId, id, c.EmpresaContratistaId, _hoy, null, null));
        yield return new(c.Id, id => new ActualizarContratoAccesoCommand(id, null, "Revisión", c.Version));
        yield return new(c.Id, id => new CancelarContratoAccesoCommand(id, c.Version));
        yield return new(c.Id, id => new CerrarContratoAccesoCommand(id, _hoy, c.Version));
        yield return new(c.Id, id => new EliminarContratoAccesoCommand(id, c.Version));
        yield return new(c.Id, id => new RenovarContratoAccesoCommand(id, _hoy.AddYears(1), c.Version));
        yield return new(c.Id, id => new FijarCondicionesContratoAccesoCommand(id, new(TipoContratoAcceso.Obra), c.Version));
        yield return new(c.Id, id => new VincularComoEnContratoCommand(id, c.Version));
        yield return new(c.Id, id => new VincularTenantContratistaCommand(id, c.Version));
        yield return new(c.Id, id => new AnadirParticipacionContratoAccesoCommand(id, c.EmpresaContratistaId, _hoy, c.Version));
        yield return new(c.Id, id => new AnularParticipacionContratoAccesoCommand(id, participacion, c.Version));
        yield return new(c.Id, id => new RetirarParticipacionContratoAccesoCommand(id, participacion, _hoy, c.Version));
        yield return new(c.Id, id => new AnadirActividadContratoCommand(id, _actividad.ActividadId));
        yield return new(_actividad.Id, id => new QuitarActividadContratoCommand(id, _hoy, "Fin de trabajos", _actividad.Version));
        yield return new(c.Id, id => new DecidirAsignacionTrabajadorCommand(id, _asignacion.Id, DecisionAsignacionTrabajador.Rechazar));
        yield return new(c.Id, id => new MarcarNoAplicaRequisitoCommand(id, _requisito.Id, null, "Visita", "Ana Ruiz", "Directora", respaldo));
        yield return new(_excepcion.Id, id => new EditarNoAplicaRequisitoCommand(id, _excepcion.Version, "Visita", "Ana Ruiz", "Directora", respaldo));
        yield return new(c.Id, id => new RegistrarEvidenciaInboundCommand(id, _documento.Id, tipo, null, fechas));
        yield return new(c.Id, id => new RegistrarVeredictoInboundCommand(id, _documento.Id, tipo, fechas));
        yield return new(veredictoAjeno, id => new DeshacerVeredictoInboundCommand(id));
        yield return new(_evidencia.Id, id => new RechazarEvidenciaInboundCommand(id,
            CausaRechazoAcreditacion.DatosErroneos, "Datos incorrectos", _evidencia.Version));
        yield return new(_evidencia.Id, id => new ValidarEvidenciaInboundCommand(id, fechas, _evidencia.Version));

        yield return new(c.CentroId, id => new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.DeCentro, id));
        yield return new(_plantilla.Id, id => new RetirarPlantillaRequisitosCommand(id, version));
        yield return new(_plantilla.Id, id => new AnadirRequisitoAPlantillaCommand(id, tipo, null, Atributos, version));
        yield return new(_plantilla.Id, id => new CrearRequisitoPropioCommand(id, "Certificado", AmbitoAplicacion.Trabajador, null, null, Atributos, version));
        yield return new(_plantilla.Id, id => new EditarRequisitoPlantillaCommand(id, _requisito.Id, Atributos, version));
        yield return new(_plantilla.Id, id => new RetirarRequisitoPlantillaCommand(id, _requisito.Id, version));
        yield return new(_requisito.Id, id => new CrearEquivalenciaDocumentalCommand(tipo, id));
        yield return new(_equivalencia.Id, id => new RetirarEquivalenciaDocumentalCommand(id, _equivalencia.Version));
        yield return new(c.Id, id => new CrearAjusteRequisitoContratoCommand(id, _requisito.Id, Cambio, null, null, "Visita", _hoy, null));
        yield return new(_ajuste.Id, id => new CambiarAjusteRequisitoContratoCommand(id, Cambio, null, "Visita", _hoy, null, _ajuste.Version));
        yield return new(_ajuste.Id, id => new AcabarAjusteRequisitoContratoCommand(id, _hoy, _ajuste.Version));
        yield return new(_ajuste.Id, id => new AnularAjusteRequisitoContratoCommand(id, "Duplicado", _ajuste.Version));

        yield return new(_autorizacion.Id, id => new AsignarTrabajadoresAutorizacionCommand(id, [trabajador], _autorizacion.Version));
        yield return new(_autorizacion.Id, id => new RetirarTrabajadorAutorizacionCommand(id, trabajador, _autorizacion.Version));
        yield return new(_autorizacion.Id, id => new RevocarAutorizacionLecturaCommand(id, _autorizacion.Version));
        yield return new(trabajador, id => new ConcederAutorizacionLecturaCommand(c.TenantId, c.Id, true, _hoy, null, [id]));
        yield return new(c.Id, id => new SubirDocumentoRequerimientoTecCommand(id, tipo, SujetoRequerimientoTec.Trabajador,
            trabajador, _hoy, null, $"{_activo:N}/prueba.pdf", null));
        yield return new(c.Id, id => new AsignarTrabajadorContratoAccesoCommand(id, c.CentroId, trabajador));
        yield return new(c.Id, id => new AsignarTrabajadoresContratoAccesoCommand(id, c.CentroId, [trabajador]));
        yield return new(_consentimientoAjeno, id => new RevocarConsentimientoLecturaCommand(id));
        yield return new(_asignacion.Id, id => new RetirarTrabajadorContratoAccesoCommand(id));
        yield return new(c.Id, id => new DecidirContratoAccesoTecCommand(id, DecisionContratoTec.Aceptar));
        yield return new(_otroTenant, id => new DecidirTenantTceCommand(id, true));
        yield return new(_revocacionAjena.Id, id => new RestablecerLecturaTenantTceCommand(c.TenantId, id));
        yield return new(_otroTenant, id => new RevocarLecturaTenantTceCommand(id));
        yield return new(trabajador, id => new DeclararPerfilTrabajadorCommand(id, "montador", [], [], "metal"));

        yield return new(_informacion.VersionVigente.Id, id => new AcusarInformacionCentroCommand(id, null, null));
        yield return new(c.CentroId, id => new PublicarInformacionCentroCommand(id, "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Leido, Pdf, "normas.pdf", _reservaGuardado));
        yield return new(_informacion.Id, id => new PublicarVersionInformacionCentroCommand(id, Pdf, "normas.pdf", "Revisión",
            _informacion.Version, _reservaGuardado));
        yield return new(_asignacion.AsignadaPorUsuarioId, id => new AsignarCentrosControlAccesoCommand(id, [c.CentroId], []));
        yield return new(trabajador, id => new EmitirCredencialCommand(_asignacion.TenantId, id));
        yield return new(_credencial.Id, id => new RegenerarCredencialCommand(id, _credencial.Version));
        yield return new(_credencial.Id, id => new RevocarCredencialCommand(id, MotivoRevocacionCredencial.PerdidaOExtravio, _credencial.Version));
        // RegistrarEntradaCommand y RegistrarSalidaCommand no van aquí: sin la capacidad de controlar el acceso en ese Centro
        // responden SinCapacidad antes de buscar nada, con el Centro ajeno y con el inexistente, y el caso no mediría la
        // búsqueda por identificador.
    }

    // Desde la identidad propietaria también se ven inserciones y modificaciones en otros Tenants.
    // xmin cambia en un UPDATE aunque el número de filas se conserve.
    private NpgsqlCommand PrepararRecuentos(NpgsqlConnection propietario)
    {
        using var db = _escenario.Propietario();
        var tablas = CoberturaPoliticasInboundTests.TablasConTenant(db).Keys.Concat(new[]
        {
            db.RegistrosAuditoria.EntityType.GetTableName()!, db.Documentos.EntityType.GetTableName()!,
            db.TiposDocumento.EntityType.GetTableName()!, db.RegistrosAccesoDocumentoSensible.EntityType.GetTableName()!
        });
        using var nombres = new NpgsqlCommandBuilder();
        var consultas = tablas.Select(t =>
        {
            var tabla = $"public.{nombres.QuoteIdentifier(t)}";
            return $"SELECT tableoid::regclass::text, count(*), sum(xmin::text::bigint)::bigint FROM {tabla} GROUP BY tableoid";
        });
        return new NpgsqlCommand(string.Join(" UNION ALL ", consultas) + " ORDER BY 1", propietario);
    }

    private static async Task<List<(string Tabla, long Filas, long Versiones)>> ContarAsync(NpgsqlCommand comando)
    {
        var resultado = new List<(string, long, long)>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            resultado.Add((lector.GetString(0), lector.GetInt64(1), lector.GetInt64(2)));
        return resultado;
    }

    private ServiceProvider ComponerAplicacion()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = _escenario.Cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(_escenario.Cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), $"respuestas-inbound-{Guid.NewGuid():N}"),
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(BaseDatosPostgresDePruebas.FirmanteContextoRls);
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IClienteActivoSeleccionado, EscenarioInbound.SinSeleccion>();
        builder.Services.AddSingleton<ICurrentUserService>(Administrador());
        builder.Services.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = _activo });
        builder.Services.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuario)));
        builder.Services.AddSingleton<IFirmanteCredencialAcceso>(new FirmanteDePrueba(_credencial, _contrato.CentroId));
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IEmailService>(new ArnesPilotoOutbound.EspiaDeCorreo());
        return builder.Services.BuildServiceProvider();
    }

    private sealed class FirmanteDePrueba(CredencialAcceso credencial, Guid centroId) : IFirmanteCredencialAcceso
    {
        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencialParaFirmar) => throw new NotSupportedException();
        public CredencialVerificada Verificar(string? token) =>
            new("k1", credencial.Id, credencial.Serie, [new CentroConFechaMaxima(centroId, DiaDeNegocio.Hoy().AddDays(30))]);
        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => [];
    }
}
