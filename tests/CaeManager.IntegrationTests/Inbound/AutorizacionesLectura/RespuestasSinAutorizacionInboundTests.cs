using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.AccesoFisico.PlantillasCredencial;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.Comercial.Commands.ContratarLineaInbound;
using CaeManager.Application.Inbound.Comercial.Commands.CorregirLineaInbound;
using CaeManager.Application.Inbound.Comercial.Commands.DarDeBajaLineaInbound;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.Trabajadores;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.ContinuarSinAutorizarLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DarConsentimientoLectura;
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
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CancelarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EliminarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.CentrosPropios;
using CaeManager.Application.Inbound.ControlAcceso.Commands.AsignarCentrosControlAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso.Commands.RotarClaveFirmaCredenciales;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;
using CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearPlantillaRequisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio;
using CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Excepciones;
using CaeManager.Application.Inbound.ContratosAcceso.Riesgos;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarEquivalenciaDocumental;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarPlantillaRequisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarRequisitoPlantilla;
using CaeManager.Application.Inbound.TrabajadoresContratistas;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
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
using Microsoft.AspNetCore.Identity;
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
    private readonly Guid _porteroTce = Guid.NewGuid();
    private Guid _contratoPendiente, _usuarioRibera, _empresaContratistaLocal, _tipoSubida;
    private ContratoAcceso _contrato = null!;
    private Centro _centroLocal = null!;
    private AsignacionTrabajadorContratoAcceso _asignacion = null!;
    private Guid _consentimientoAjeno;
    private Documento _documento = null!;
    private DocumentoInformacionCentro _informacion = null!;
    private ReglaAvisoTenantInbound _reglaAjena = null!;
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
        _contratoPendiente = await control.ContratosAcceso.IgnoreQueryFilters()
            .Where(c => c.Notas == InboundDemoSeeder.Contratos.RiberaPendiente && c.TenantContratistaId == _otroTenant
                && c.Estado == EstadoContratoAcceso.PendienteDeConfirmar && !c.EstaEliminado)
            .Select(c => c.Id).SingleAsync();
        _asignacion = await control.AsignacionesTrabajadorContratoAcceso.IgnoreQueryFilters()
            .FirstAsync(a => a.ContratoAccesoId == _contrato.Id && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada);
        // Moncayo ya tiene consentimiento y asignaciones confirmadas, ajenos a Somontano.
        await using (var moncayo = _escenario.Propietario(_asignacion.TenantId))
        {
            _consentimientoAjeno = await moncayo.ConsentimientosLecturaDocumental
                .Where(c => c.RevocadoEnUtc == null).Select(c => c.Id).SingleAsync();
            // Solo Moncayo ha confirmado a Ribera como Tenant TCE. Somontano no puede decidir ni revocar por esa relación.
            moncayo.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(
                _otroTenant, _asignacion.AsignadaPorUsuarioId, DateTime.UtcNow));
            await moncayo.SaveChangesAsync();
        }
        _documento = await control.Documentos.IgnoreQueryFilters()
            .FirstAsync(d => d.TenantId == _asignacion.TenantId && d.TrabajadorId == _asignacion.TrabajadorId && d.ArchivoUrl != null);

        // Somontano ya participa como Tenant TEC. La línea propia permite llegar también
        // a los handlers del Tenant TCE sin que los rechace la puerta comercial.
        var ahora = DateTime.UtcNow;
        await using var activo = _escenario.Propietario(_activo);
        var contraparte = Empresa.CrearComoContraparte("Empresa contratista local", "B10380194");
        activo.Empresas.Add(contraparte);
        _empresaContratistaLocal = contraparte.Id;
        var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial local", "B10380186", false, null, null);
        activo.Empresas.Add(clienteEmpresarial);
        _centroLocal = new Centro(clienteEmpresarial.Id, clienteEmpresarial.Id, "Nave local");
        // El alta ordena por Id. El Centro válido debe guardarse antes de buscar el ajeno o el inexistente.
        activo.Entry(_centroLocal).Property(c => c.Id).CurrentValue = Guid.Parse("00000000-0000-0000-0000-000000000001");
        activo.Centros.Add(_centroLocal);
        activo.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_SomontanoPrueba",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, ahora.AddDays(-10), ahora));
        await activo.SaveChangesAsync();

        await using var db = _escenario.Propietario(_contrato.TenantId);
        var autor = _administradorTce = await db.Users.Where(u => u.Email == InboundDemoSeeder.EmailAdministradorTce)
            .Select(u => u.Id).SingleAsync();
        var rol = await db.Roles.Where(r => r.Name == Roles.ControlAcceso).Select(r => r.Id).SingleAsync();
        db.Users.Add(new ApplicationUser
        {
            Id = _porteroTce,
            TenantId = _contrato.TenantId,
            NombreCompleto = "Cuenta de portería",
            UserName = "porteria@caemanager.local",
            NormalizedUserName = "PORTERIA@CAEMANAGER.LOCAL",
        });
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = _porteroTce, RoleId = rol });
        var actividad = new ActividadCatalogo("prueba-equivalencia", "Mantenimiento de equipos");
        var tipo = new TipoDocumento("Formación de mantenimiento", null, false, 1, AmbitoAplicacion.Trabajador);
        var certificado = new TipoDocumento("Certificado de mantenimiento", null, false, 2, AmbitoAplicacion.Trabajador);
        var respaldo = new TipoDocumento("Respaldo de la excepción", null, false, 3, AmbitoAplicacion.Empresa);
        var subida = new TipoDocumento("Formación de montaje", null, false, 4, AmbitoAplicacion.Trabajador);
        db.CatalogoActividades.Add(actividad);
        db.TiposDocumento.AddRange(tipo, certificado, respaldo, subida);
        await db.SaveChangesAsync();

        _plantilla = PlantillaRequisitos.ParaActividad(actividad);
        _requisito = _plantilla.AnadirRequisito(tipo, null, Atributos);
        // El requisito anterior queda excluido para todos los sujetos por el «No aplica».
        _tipoSubida = _plantilla.AnadirRequisito(subida, null, Atributos).TipoDocumentoId;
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
        _usuarioRibera = await ribera.Users.IgnoreQueryFilters().Where(u => u.Email == InboundDemoSeeder.EmailUsuarioRibera)
            .Select(u => u.Id).SingleAsync();
        _revocacionAjena = RevocacionLecturaTenantTce.Revocar(_contrato.TenantId, _usuarioRibera, ahora);
        ribera.RevocacionesLecturaTenantTce.Add(_revocacionAjena);
        await ribera.SaveChangesAsync();

        // El vínculo exige la misma transacción que la revisión de la regla y el contexto firmado del Tenant TCE.
        await using var tce = RuntimeComoAdministradorTce();
        var centroId = await tce.Centros.Where(c => c.Id == _contrato.CentroId && !c.EstaEliminado)
            .Select(c => c.Id).SingleAsync();
        _reglaAjena = ReglaAvisoTenantInbound.Propia("Aviso de documento nuevo", PautaAvisoInbound.DocumentoNuevo(),
            _hoy, todosLosCentros: false, [centroId], new HashSet<Guid> { centroId });
        tce.ReglasAvisoInbound.Add(_reglaAjena);
        await tce.SaveChangesAsync();

        _presupuesto.TryReservar(Pdf.Length, out _reservaGuardado).Should().BeTrue();
    }

    public Task DisposeAsync()
    {
        _reservaGuardado.Dispose();
        return _datos.DisposeAsync();
    }

    private static CurrentUserServiceFalso Administrador(Guid tenantId, Guid usuarioId) =>
        new(usuarioId, Roles.Administrador, tenantId, papel: PapelActivo.TenantDeOrigen);

    [Fact]
    public async Task Las_funciones_ordinarias_no_distinguen_el_identificador_ajeno_del_inexistente()
    {
        await using var db = RuntimeComoAdministrador(_activo, _usuario);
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

        async Task ComprobarAsync(Guid ajeno, string sql, object? esperado = null, string? estadoSql = null)
        {
            using var comprobaciones = new AssertionScope(sql);
            string? mensaje = null;
            foreach (var id in new[] { ajeno, Guid.NewGuid() })
            {
                await using var comando = new NpgsqlCommand(sql, conexion);
                comando.Parameters.AddWithValue("id", id);
                comando.Parameters.AddWithValue("documento", _documento.Id);
                comando.Parameters.AddWithValue("archivo", _documento.ArchivoUrl!);
                comando.Parameters.AddWithValue("tec", _asignacion.TenantId);
                comando.Parameters.AddWithValue("centro", _contrato.CentroId);
                comando.Parameters.AddWithValue("asignacion", _asignacion.Id);
                comando.Parameters.AddWithValue("trabajador", _asignacion.TrabajadorId);
                comando.Parameters.AddWithValue("version", _contrato.Version);
                comando.Parameters.AddWithValue("desde", _hoy.AddDays(-1));
                comando.Parameters.AddWithValue("hasta", _hoy.AddDays(1));
                comando.Parameters.AddWithValue("testigo", testigo);
                if (estadoSql is null)
                {
                    // ExecuteScalar distingue cero filas (null) de una fila con NULL (DBNull).
                    (await comando.ExecuteScalarAsync()).Should().Be(esperado, "identificador {0}", id);
                }
                else
                {
                    var error = await Assert.ThrowsAsync<PostgresException>(() => comando.ExecuteScalarAsync());
                    error.SqlState.Should().Be(estadoSql, "identificador {0}", id);
                    mensaje ??= error.MessageText;
                    error.MessageText.Should().Be(mensaje, "identificador {0}", id);
                }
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

        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_reservar_lectura('Asignaciones', @id, NULL)", DBNull.Value);
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_autorizacion_del_contrato(@id)");
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_documentos_autorizados(@id)", estadoSql: PostgresErrorCodes.InsufficientPrivilege);
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_archivo_autorizado(@id, @documento)");
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_bloquear_fechas_documento(@id, @documento, @archivo)");
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_bloquear_certificado_aptitud(@id, @documento, @archivo)");
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_bloquear_trabajador_del_documento(@tec, @id, @documento, @trabajador)", false);
        await ComprobarAsync(_asignacion.TrabajadorId, "SELECT 1 FROM public.app_inbound_tce_asignaciones_confirmadas(@tec, @centro, @id)");
        await ComprobarAsync(_contrato.CentroId, "SELECT 1 FROM public.app_inbound_tce_coteja_identidad(@tec, @id, @trabajador, NULL)");
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_tce_trabajador_asignado(@id, @trabajador)", false);
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_tce_asignaciones_pendientes(ARRAY[@id])", 0);
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_tenant_tec_elegible_para_contrato(@id)", false);
        // app_operacion_inbound_amparada no va aquí: con una Asignación de Operación interna devuelve false para cualquier
        // llamante, así que el caso no podría fallar. Su frontera de Tenant la prueba FuncionAmparoInboundBajoRuntimeTests.
        await ComprobarAsync(_informacion.VersionVigente.Id, "SELECT 1 FROM public.app_inbound_tec_archivo_informacion_centro(@id)");
        const string acuse = "SELECT public.app_inbound_tec_acusar_informacion_centro(@id, NULL, NULL)";
        const string asignable = "SELECT 1 FROM public.app_inbound_tec_participacion_asignable(@id)";
        await ComprobarAsync(_informacion.VersionVigente.Id, acuse, estadoSql: "P0002");
        await ComprobarAsync(_contrato.Id, asignable);

        // Los listados no reciben un identificador. Se comprueba su resultado por la clave que exponen.
        await ComprobarAsync(_contrato.Id, """SELECT 1 FROM public.app_inbound_tec_contratos_vinculados() WHERE "ContratoAccesoId" = @id""");
        await ComprobarAsync(_contrato.Id, """SELECT 1 FROM public.app_inbound_tec_participacion_vigente() WHERE "ContratoAccesoId" = @id""");
        await ComprobarAsync(_contrato.Id, "SELECT 1 FROM public.app_inbound_tec_idiomas_formulario(@id)");
        await ComprobarAsync(_contrato.Id, """SELECT 1 FROM public.app_inbound_tec_requerimientos() WHERE "ContratoAccesoId" = @id""");
        await ComprobarAsync(_contrato.Id, """SELECT 1 FROM public.app_inbound_tec_veredictos() WHERE "ContratoAccesoId" = @id""", estadoSql: PostgresErrorCodes.InsufficientPrivilege);
        await ComprobarAsync(_credencial.Id, """SELECT 1 FROM public.app_inbound_tec_credenciales() WHERE "CredencialId" = @id""");
        await ComprobarAsync(_contrato.CentroId, """SELECT 1 FROM public.app_inbound_tec_ingresos(@desde, @hasta) WHERE "CentroId" = @id""");
        await ComprobarAsync(_informacion.VersionVigente.Id, """SELECT 1 FROM public.app_inbound_tec_informacion_centro() WHERE "VersionId" = @id""");

        // También se llama directamente a las funciones de decisión que el handler puede descartar antes de llegar al SQL.
        const string decision = "SELECT public.app_inbound_tec_decidir_contrato(@id, true)";
        await ComprobarAsync(_contratoPendiente, decision, DBNull.Value);
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_tce_decidir_asignacion(@id, @asignacion, true, false)", "NoEncontrada");
        await ComprobarAsync(_contrato.Id, "SELECT public.app_inbound_vincular_contrato_por_cif(@id, @version)", "SinCoincidencia");
        await ComprobarAsync(_documento.Id, "SELECT 1 FROM public.app_inbound_senalar('DocumentoSubido', @id)", 1);

        // Los mismos identificadores sí sirven al Tenant TEC vinculado. Se revierten el acuse y la decisión.
        await using var moncayo = RuntimeComoAdministrador(_asignacion.TenantId, _asignacion.AsignadaPorUsuarioId);
        await using var ribera = RuntimeComoAdministrador(_otroTenant, _usuarioRibera);
        (await LeerComoTecAsync(moncayo, asignable, _contrato.Id)).Should().Be(1);
        (await LeerComoTecAsync(moncayo,
            """SELECT 1 FROM public.app_inbound_tec_requerimientos() WHERE "ContratoAccesoId" = @id AND "TipoDocumentoId" = @tipo""",
            _contrato.Id)).Should().Be(1);
        (await LeerComoTecAsync(moncayo, acuse, _informacion.VersionVigente.Id)).Should().BeOfType<Guid>();
        (await LeerComoTecAsync(ribera, decision, _contratoPendiente)).Should().Be("PropiaActividadPendiente");
        await using var tce = RuntimeComoAdministradorTce();
        var pendiente = await tce.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoPendiente);
        pendiente.Estado.Should().Be(EstadoContratoAcceso.PendienteDeConfirmar);
        var condiciones = pendiente.Condiciones;
        condiciones.PropiaActividad.Should().Be(PropiaActividadContrato.NoLoSe);
        pendiente.FijarCondiciones(new(condiciones.Tipo, PropiaActividadContrato.Si, condiciones.NivelMaxSubcontrata,
            condiciones.CupoTrabajadores, condiciones.CupoSubcontratas, condiciones.MotivoCupo, condiciones.CupoTrabajadoresSubcontratista));
        await tce.SaveChangesAsync();
        (await LeerComoTecAsync(ribera, decision, _contratoPendiente)).Should().Be("Activo");
    }

    private CaeManagerDbContext RuntimeComoAdministrador(Guid tenantId, Guid usuarioId) =>
        _escenario.Runtime(new TenantActualAmbiental { TenantId = tenantId }, Administrador(tenantId, usuarioId));

    private async Task<object?> LeerComoTecAsync(CaeManagerDbContext db, string sql, Guid id)
    {
        await using var transaccion = await db.Database.BeginTransactionAsync();
        await using var comando = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
        comando.Parameters.AddWithValue("id", id);
        comando.Parameters.AddWithValue("tipo", _tipoSubida);
        var resultado = await comando.ExecuteScalarAsync();
        await transaccion.RollbackAsync();
        return resultado;
    }

    private CaeManagerDbContext RuntimeComoAdministradorTce() => RuntimeComoAdministrador(_contrato.TenantId, _administradorTce);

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

    private sealed record Caso(Guid Ajeno, Error Esperado, Func<Guid, object> Crear);

    private static readonly Dictionary<Type, string> Exclusiones = new()
    {
        [typeof(CambiarAltaSubcontratacionCommand)] = "Configura la tramitación de altas de Empresas subcontratadas del Tenant TCE activo.",
        [typeof(CambiarPlazoRegistrosAccesoCommand)] = "Configura el plazo de los registros de acceso del Tenant TCE activo.",
        [typeof(CambiarInterruptorCadenaInboundCommand)] = "Configura una cadena del Tenant actual por enumeración.",
        [typeof(CrearOActualizarPlantillaCredencialCommand)] = "Plantilla única por Tenant. El Guid es de concurrencia.",
        [typeof(RotarClaveFirmaCredencialesCommand)] = "Rota la clave vigente sin seleccionar una clave por identificador.",
        [typeof(ContratarLineaInboundCommand)] = "Aprovisionamiento por Pagador TALVEG en Stripe, sin identificador de fila Inbound.",
        [typeof(CorregirLineaInboundCommand)] = "Corrige la línea del Tenant de aprovisionamiento; el identificador solo se compara con la vigente, no elige fila.",
        [typeof(DarDeBajaLineaInboundCommand)] = "Da de baja la línea del Tenant de aprovisionamiento; el identificador solo se compara con la vigente, no elige fila.",
        [typeof(MaterializarVeredictosInboundCommand)] = "El identificador solo da prioridad entre los candidatos legibles: uno ajeno no se toma, igual que uno inexistente (VeredictosInboundTests).",
        [typeof(DarConsentimientoLecturaCommand)] = "Recibe la versión del texto del consentimiento.",
        [typeof(ContinuarSinAutorizarLecturaCommand)] = "Recibe la versión del texto y la Empresa propia que se mostraron.",
        [typeof(CrearCentroPropioCommand)] = "Alta de un Centro del Tenant activo sobre su única Empresa propia, sin recibir identificadores.",
        [typeof(DarDeAltaEmpresaContratistaCommand)] = "Alta por CIF y razón social.",
        [typeof(ImportarEmpresasContratistasCommand)] = "Importa filas de Empresas por CIF.",
        [typeof(RegistrarEntradaCommand)] = "Sin capacidad de control en el Centro se rechaza antes de la búsqueda.",
        [typeof(RegistrarSalidaCommand)] = "Sin capacidad de control en el Centro se rechaza antes de la búsqueda.",
        [typeof(RegistrarSalidaManualCommand)] = "Sin capacidad de control en el Centro se rechaza antes de buscar la entrada.",
    };

    [Fact]
    public async Task Los_comandos_por_identificador_devuelven_el_mismo_error_sin_escribir()
    {
        var veredictoAjeno = await SembrarVeredictoAjenoAsync();
        await using var tce = ComponerAplicacion(_contrato.TenantId, _administradorTce);
        await using var servicios = ComponerAplicacion(_activo, _usuario);
        await ComprobarLecturasAsync(tce, veredictoAjeno, esTce: true);
        await ComprobarLecturasAsync(servicios, veredictoAjeno, esTce: false);
        await using var propietario = new NpgsqlConnection(_escenario.Cadena);
        await propietario.OpenAsync();
        await using var recuentos = PrepararRecuentos(propietario);
        var antes = await ContarAsync(recuentos);
        antes.Select(r => r.Tabla.Trim('"')).Should().Contain("ReglasAvisoInbound").And.Contain("ReglasAvisoCentrosInbound");
        var casos = Casos(veredictoAjeno).ToArray();
        const string raiz = "CaeManager.Application.Inbound";
        var comandos = typeof(CrearContratoAccesoCommand).Assembly.GetTypes()
            .Where(t => t.Name.EndsWith("Command", StringComparison.Ordinal)
                && (t.Namespace == raiz || t.Namespace?.StartsWith(raiz + ".", StringComparison.Ordinal) == true));
        var cubiertos = casos.Select(c => c.Crear(c.Ajeno).GetType()).Concat(Exclusiones.Keys);
        cubiertos.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(comandos);
        Exclusiones.Values.Should().OnlyContain(motivo => !string.IsNullOrWhiteSpace(motivo));

        async Task<(string Codigo, string Mensaje, TimeSpan? ReintentarTras)> EjecutarAsync(object comando)
        {
            await using var ambito = servicios.CreateAsyncScope();
            var guardadosEnTransaccion = new HashSet<Guid>();
            if (comando is CrearContratosAccesoCommand)
            {
                var db = Assert.IsType<CaeManagerDbContext>(ambito.ServiceProvider.GetRequiredService<IContratosAccesoQueryContext>());
                db.SavedChanges += (_, _) =>
                {
                    if (db.Database.CurrentTransaction is not null)
                        guardadosEnTransaccion.UnionWith(db.ContratosAcceso.Local.Select(c => c.CentroId));
                };
            }
            var respuesta = await ambito.ServiceProvider.GetRequiredService<ISender>().Send(comando);
            var resultado = respuesta.Should().BeAssignableTo<Result>().Which;
            resultado.EsFallido.Should().BeTrue();
            if (comando is CrearContratosAccesoCommand)
                guardadosEnTransaccion.Should().ContainSingle().Which.Should().Be(_centroLocal.Id);
            (await ContarAsync(recuentos)).Should().Equal(antes);
            return (resultado.Error.Codigo, resultado.Error.Mensaje, resultado.Error.ReintentarTras);
        }

        foreach (var caso in casos)
        {
            var ajeno = caso.Crear(caso.Ajeno);
            using var comprobaciones = new AssertionScope(ajeno.GetType().Name);
            var error = await EjecutarAsync(ajeno);
            error.Should().Be(await EjecutarAsync(caso.Crear(Guid.NewGuid())));
            error.Codigo.Should().Be(caso.Esperado.Codigo);
        }
    }

    // Un segundo filtro puede ocultar la lectura de la primera fila: en DeshacerVeredicto, por ejemplo,
    // otro autor también da NoEncontrado. La misma consulta debe ver la fila solo desde el Tenant TCE propietario.
    private async Task ComprobarLecturasAsync(ServiceProvider servicios, Guid veredictoAjeno, bool esTce)
    {
        await using var ambito = servicios.CreateAsyncScope();
        T Servicio<T>() where T : notnull => ambito.ServiceProvider.GetRequiredService<T>();
        void Comprobar<T>(T? fila, Guid id) where T : EntidadConTenant =>
            (fila?.Id).Should().Be(esTce ? id : null, "lectura de {0} desde {1}", typeof(T).Name, esTce ? "el Tenant TCE" : "Somontano");

        Comprobar(await Servicio<IContratoAccesoRepository>().ObtenerPorIdAsync(_contrato.Id), _contrato.Id);
        Comprobar(await Servicio<IActividadContratoRepository>().ObtenerPorIdAsync(_actividad.Id), _actividad.Id);
        Comprobar(await Servicio<IExcepcionRequisitoRepository>().ObtenerPorIdAsync(_excepcion.Id), _excepcion.Id);
        Comprobar(await Servicio<IEvidenciaInboundRepository>().ObtenerVigentePorIdAsync(_evidencia.Id, CancellationToken.None), _evidencia.Id);
        Comprobar(await Servicio<IVeredictoInboundRepository>().ObtenerPorIdAsync(veredictoAjeno, CancellationToken.None), veredictoAjeno);
        Comprobar(await Servicio<IPlantillaRequisitosRepository>().ObtenerPorIdAsync(_plantilla.Id), _plantilla.Id);
        Comprobar(await Servicio<IEquivalenciaDocumentalRepository>().ObtenerPorIdAsync(_equivalencia.Id), _equivalencia.Id);
        Comprobar(await Servicio<IAjusteRequisitoContratoRepository>().ObtenerPorIdAsync(_ajuste.Id), _ajuste.Id);
        Comprobar(await Servicio<IDocumentoInformacionCentroRepository>().ObtenerConVersionesAsync(_informacion.Id), _informacion.Id);
        var regla = await Servicio<IReglasAvisoInboundRepository>().ObtenerParaEditarAsync(_reglaAjena.Id, CancellationToken.None);
        Comprobar(regla, _reglaAjena.Id);
        Comprobar(await Servicio<ICredencialAccesoRepository>().ObtenerPorIdAsync(_credencial.Id), _credencial.Id);
        // Emitir y regenerar exigen también una asignación confirmada en el contrato de la evidencia.
        var asignaciones = await Servicio<IContratosAccesoQueryContext>().ListarAsignacionesConfirmadasAsync(
            _asignacion.TenantId, null, _asignacion.TrabajadorId, CancellationToken.None);
        asignaciones.Contains(new AsignacionIndividualConfirmada(_asignacion.TrabajadorId, _contrato.Id, _contrato.CentroId))
            .Should().Be(esTce);
        if (!esTce)
        {
            // La consulta exige la misma capacidad, línea Inbound vigente y cartera que el comando.
            var reglas = await Servicio<ISender>().Send(new ObtenerReglasAvisoInboundQuery());
            reglas.EsExitoso.Should().BeTrue();
            reglas.Valor.Centros.Should().Contain(c => c.Id == _centroLocal.Id);

            // DeclararPerfilTrabajador vuelve a comprobar la pertenencia al bloquear al Trabajador.
            (await Servicio<IPerfilTrabajadorRepository>().ExisteTrabajadorDelTenantAsync(
                _asignacion.TrabajadorId, CancellationToken.None)).Should().BeFalse();
            (await ContratoAccesoAutorizacion.VisibleAsync(
                _contrato.ClienteEmpresarialId, Servicio<IAlcanceDatosService>(), CancellationToken.None))
                .Should().BeTrue("el ámbito efectivo del usuario debe permitir llegar a la búsqueda del Centro");
            return;
        }

        regla!.Revision.Should().Be(_reglaAjena.Revision);
        regla.Centros.Should().ContainSingle().Which.CentroId.Should().Be(_contrato.CentroId);

        // Con la cuenta visible bajo RLS, solo cambia el Tenant que se pide al directorio.
        var directorio = Servicio<IDirectorioUsuariosService>();
        (await directorio.EsCuentaActivaConRolAsync(_porteroTce, _contrato.TenantId, Roles.ControlAcceso)).Should().BeTrue();
        (await directorio.EsCuentaActivaConRolAsync(_porteroTce, _activo, Roles.ControlAcceso)).Should().BeFalse();
    }

    private async Task<Guid> SembrarVeredictoAjenoAsync()
    {
        // Otro original para no duplicar el par de la evidencia. El disparador comprueba al autor del contexto firmado.
        await using var moncayo = _escenario.Propietario(_asignacion.TenantId);
        var otro = await moncayo.Documentos.FirstAsync(d =>
            d.TrabajadorId == _asignacion.TrabajadorId && d.Id != _documento.Id && d.ArchivoUrl != null);
        await using var tce = RuntimeComoAdministradorTce();
        await tce.Database.OpenConnectionAsync();
        // Vencido hace más que la espera de CerrarVeredictoInboundCommand, para que no sea ese filtro lo que lo oculte.
        var antiguedad = VeredictoInbound.VentanaDeshacer + 2 * CerrarVeredictoInboundCommand.Espera;
        var reloj = await RelojDeVeredictos.FijarAsync(_escenario.Cadena);
        await reloj.AvanzarAsync(-antiguedad);
        var veredicto = VeredictoInbound.Validar(new(_contrato.Id, _asignacion.TenantId, otro.Id, new string('c', 64),
            _requisito.TipoDocumentoId, otro.FechaEmision, otro.FechaVencimiento),
            ViaVeredictoInbound.Manual, _administradorTce, reloj.AhoraUtc);
        tce.VeredictosInbound.Add(veredicto);
        await tce.SaveChangesAsync();
        await reloj.AvanzarAsync(antiguedad);
        return veredicto.Id;
    }

    private IEnumerable<Caso> Casos(Guid veredictoAjeno)
    {
        var c = _contrato;
        var participacion = c.Participaciones.Single().Id;
        var trabajador = _asignacion.TrabajadorId;
        var tipo = _requisito.TipoDocumentoId;
        var fechas = new FechasDocumentoVistas(_documento.FechaEmision, _documento.FechaVencimiento);
        var respaldo = _excepcion.DocumentoRespaldoId!.Value;
        var version = _plantilla.Version;

        yield return new(c.CentroId, ContratoAccesoErrores.CentroNoEncontrado,
            id => new CrearContratoAccesoCommand(c.ClienteEmpresarialId, id, _empresaContratistaLocal, _hoy, null, null,
                ContactoNombre: "Ana Ruiz", ContactoCorreo: "ana.ruiz@example.com"));
        yield return new(c.CentroId, CrearContratosAccesoCommand.FalloEnCentro(1, ContratoAccesoErrores.CentroNoEncontrado),
            id => new CrearContratosAccesoCommand(new CrearContratoAccesoCommand(
                _centroLocal.ClienteId, _centroLocal.Id, _empresaContratistaLocal, _hoy, null, null,
                ContactoNombre: "Ana Ruiz", ContactoCorreo: "ana.ruiz@example.com"), [id]));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new ActualizarContratoAccesoCommand(id, null, CambioNotasContrato.Fijar("Revisión"), c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new CancelarContratoAccesoCommand(id, c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new CambiarSuspensionContratoAccesoCommand(id, AccionSuspensionContrato.Reanudar, c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new CerrarContratoAccesoCommand(id, _hoy, c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new EliminarContratoAccesoCommand(id, c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new RenovarContratoAccesoCommand(id, _hoy.AddYears(1), c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new FijarCondicionesContratoAccesoCommand(id, new(TipoContratoAcceso.Obra), c.Version));
        yield return new(c.Id, VinculoTenantContratistaErrores.NoEncontrado,
            id => new VincularComoEnContratoCommand(id, c.Version, "B10380194"));
        yield return new(c.Id, VinculoTenantContratistaErrores.NoEncontrado,
            id => new VincularTenantContratistaCommand(id, c.Version, "B10380194"));
        yield return new(
            c.Id,
            VinculoTenantContratistaErrores.NoEncontrado,
            id => new InvitarAlAltaTecCommand(id, c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new AnadirParticipacionContratoAccesoCommand(id, _empresaContratistaLocal, _hoy, c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new AnularParticipacionContratoAccesoCommand(id, participacion, c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new RetirarParticipacionContratoAccesoCommand(id, participacion, _hoy, c.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new AnadirActividadContratoCommand(id, _actividad.ActividadId));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new GestionarExcepcionAccesoCommand(id, c.Version,
                new CambioExcepcionAcceso.Retirar(Guid.NewGuid(), null, "Cambio de turno")));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new GestionarRiesgoContratoCommand(id, c.Version, new CambioRiesgoContrato.Proponer(_actividad.ActividadId)));
        yield return new(_actividad.Id, ActividadContratoErrores.NoEncontrada,
            id => new QuitarActividadContratoCommand(id, _hoy, "Fin de trabajos", _actividad.Version));
        yield return new(c.Id, DecisionAsignacionTrabajadorErrores.NoEncontrada,
            id => new DecidirAsignacionTrabajadorCommand(id, _asignacion.Id, DecisionAsignacionTrabajador.Rechazar,
                EstadoAsignacionTrabajadorContrato.Confirmada));
        yield return new(c.Id, EscrituraTrabajadorContratistaErrores.NoEncontrada,
            id => new DarDeAltaTrabajadorContratistaCommand(id, "Ana", "Ruiz", "12345678Z", null, TipoContratacion.CuentaAjena, [id]));
        yield return new(c.Id, EscrituraTrabajadorContratistaErrores.NoEncontrada,
            id => new CorregirTrabajadorContratistaCommand(id, trabajador, Guid.NewGuid(), "Ana", "Ruiz", "12345678Z", null, []));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new MarcarNoAplicaRequisitoCommand(id, _requisito.Id, null, "Visita", "Ana Ruiz", "Directora", respaldo));
        yield return new(_excepcion.Id, NoAplicaRequisitoErrores.NoEncontrado,
            id => new EditarNoAplicaRequisitoCommand(id, _excepcion.Version, "Visita", "Ana Ruiz", "Directora", respaldo));
        yield return new(c.Id, EvidenciaInboundErrores.NoEncontrada,
            id => new RegistrarEvidenciaInboundCommand(id, _documento.Id, tipo, null, fechas));
        yield return new(c.Id, EvidenciaInboundErrores.NoEncontrada,
            id => new RegistrarVeredictoInboundCommand(id, _documento.Id, tipo, fechas, HuellaVista: null));
        yield return new(c.Id, VeredictoInboundErrores.NoEncontrado,
            id => new DecidirRevalidacionInboundCommand(id, _documento.Id,
                new(tipo, tipo, tipo, tipo, DateTime.UnixEpoch, null, [], 0, true, false), AccionRevalidacionInbound.Validar)
            { IdentidadVista = new("12345678Z") });
        yield return new(veredictoAjeno, VeredictoInboundErrores.NoEncontrado,
            id => new DeshacerVeredictoInboundCommand(id));
        yield return new(veredictoAjeno, VeredictoInboundErrores.NoEncontrado,
            id => new CerrarVeredictoInboundCommand(id));
        yield return new(_evidencia.Id, EvidenciaInboundErrores.NoEncontrada,
            id => new RechazarEvidenciaInboundCommand(id,
                CausaRechazoEvidenciaInbound.DatosErroneos, "Datos incorrectos", _evidencia.Version));
        yield return new(_evidencia.Id, EvidenciaInboundErrores.NoEncontrada,
            id => new ValidarEvidenciaInboundCommand(id, fechas, _evidencia.Version) { IdentidadVista = new("12345678Z") });

        yield return new(c.CentroId, PlantillaRequisitosErrores.ReferenciaNoEncontrada,
            id => new CrearPlantillaRequisitosCommand(TipoPlantillaRequisitos.DeCentro, id));
        yield return new(_plantilla.Id, PlantillaRequisitosErrores.NoEncontrada,
            id => new RetirarPlantillaRequisitosCommand(id, version));
        yield return new(_plantilla.Id, PlantillaRequisitosErrores.NoEncontrada,
            id => new AnadirRequisitoAPlantillaCommand(id, tipo, null, Atributos, version));
        yield return new(_plantilla.Id, PlantillaRequisitosErrores.NoEncontrada,
            id => new CrearRequisitoPropioCommand(id, "Certificado", AmbitoAplicacion.Trabajador, null, null, Atributos, version));
        yield return new(_plantilla.Id, PlantillaRequisitosErrores.NoEncontrada,
            id => new EditarRequisitoPlantillaCommand(id, _requisito.Id, Atributos, version));
        yield return new(_plantilla.Id, PlantillaRequisitosErrores.NoEncontrada,
            id => new AplicarEdicionGeneralCommand(new(id, _requisito.Id, version, Atributos), new(1, 0, default, "previa")));
        yield return new(_plantilla.Id, PlantillaRequisitosErrores.NoEncontrada,
            id => new RetirarRequisitoPlantillaCommand(id, _requisito.Id, version));
        yield return new(_requisito.Id, EquivalenciaDocumentalErrores.RequisitoNoEncontrado,
            id => new CrearEquivalenciaDocumentalCommand(tipo, id));
        yield return new(_equivalencia.Id, EquivalenciaDocumentalErrores.NoEncontrada,
            id => new RetirarEquivalenciaDocumentalCommand(id, _equivalencia.Version));
        yield return new(c.Id, ContratoAccesoErrores.NoEncontrado,
            id => new CrearAjusteRequisitoContratoCommand(id, _requisito.Id, Cambio, null, null, "Visita", _hoy, null));
        yield return new(_ajuste.Id, AjusteRequisitoContratoErrores.NoEncontrado,
            id => new CambiarAjusteRequisitoContratoCommand(id, Cambio, null, "Visita", _hoy, null, _ajuste.Version));
        yield return new(_ajuste.Id, AjusteRequisitoContratoErrores.NoEncontrado,
            id => new AcabarAjusteRequisitoContratoCommand(id, _hoy, _ajuste.Version));
        yield return new(_ajuste.Id, AjusteRequisitoContratoErrores.NoEncontrado,
            id => new AnularAjusteRequisitoContratoCommand(id, "Duplicado", _ajuste.Version));

        yield return new(c.Id, FormularioCentroErrores.NoDisponible,
            id => new GenerarFormularioCentroTecCommand(new(id, Guid.NewGuid(), "es", [trabajador], [])));
        yield return new(c.Id, FormularioCentroErrores.NoDisponible,
            id => new SubirFormularioCentroTecCommand(id, null, Stream.Null, 0));
        yield return new(c.Id, SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado,
            id => new SubirDocumentoRequerimientoTecCommand(id, _tipoSubida, SujetoRequerimientoTec.Trabajador,
                trabajador, _hoy, null, $"{_activo:N}/prueba.pdf", null));
        yield return new(_empresaContratistaLocal, ImportarTrabajadoresTecCommandHandler.EmpresaNoDisponible,
            id => new ImportarTrabajadoresTecCommand(id, [new(2, "Ana", "Vidal", "12345678Z", "Cuenta ajena")]));
        yield return new(c.Id, DecisionesTenantTecErrores.ContratoNoEncontrado,
            id => new GestionarPropuestaSubcontratacionTecCommand(
                new OperacionPropuestaTec.Proponer(id, Guid.NewGuid(), _hoy, "Ana", "ana@example.org")));
        yield return new(c.Id, DecisionesTenantTecErrores.ContratoNoEncontrado,
            id => new AsignarTrabajadorContratoAccesoCommand(id, c.CentroId, trabajador));
        yield return new(c.Id, DecisionesTenantTecErrores.ContratoNoEncontrado,
            id => new AsignarTrabajadoresContratoAccesoCommand(id, c.CentroId, [trabajador]));
        yield return new(_consentimientoAjeno, ConsentimientoLecturaErrores.SinConsentimiento,
            id => new RevocarConsentimientoLecturaCommand(id));
        yield return new(_asignacion.Id, DecisionesTenantTecErrores.AsignacionNoEncontrada,
            id => new RetirarTrabajadorContratoAccesoCommand(id, EstadoAsignacionTrabajadorContrato.Confirmada));
        yield return new(_contratoPendiente, DecisionesTenantTecErrores.ContratoNoEncontrado,
            id => new DecidirContratoAccesoTecCommand(id, DecisionContratoTec.Aceptar));
        yield return new(_otroTenant, ConsentimientoLecturaErrores.SinContratoVinculado,
            id => new DecidirTenantTceCommand(id, true));
        yield return new(_revocacionAjena.Id, ConsentimientoLecturaErrores.SinRevocacion,
            id => new RestablecerLecturaTenantTceCommand(c.TenantId, id));
        yield return new(_otroTenant, ConsentimientoLecturaErrores.SinContratoVinculado,
            id => new RevocarLecturaTenantTceCommand(id));
        yield return new(trabajador, DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado,
            id => new DeclararPerfilTrabajadorCommand(id, "montador", [], [], "metal"));

        yield return new(_reglaAjena.Id, ConfiguracionInboundErrores.Conflicto,
            id => new GuardarReglaAvisoInboundCommand(AccionReglaAviso.Pausar, new(id, null, _reglaAjena.Revision)));
        yield return new(_informacion.VersionVigente.Id, InformacionCentroErrores.VersionNoEncontrada,
            id => new AcusarInformacionCentroCommand(id, null, null));
        yield return new(c.CentroId, CaeManager.Application.Inbound.AccesoFisico.Presentes.GestionarSucesoCentroCommandHandler.NoDisponible,
            id => new CaeManager.Application.Inbound.AccesoFisico.Presentes.GestionarSucesoCentroCommand(id,
                new CaeManager.Application.Inbound.AccesoFisico.Presentes.CerrarSuceso(Guid.NewGuid(), Guid.NewGuid())));
        yield return new(c.CentroId, CaeManager.Application.Inbound.AccesoFisico.Presentes.PlanificarCentroCommandHandler.NoDisponible,
            id => new CaeManager.Application.Inbound.AccesoFisico.Presentes.PlanificarCentroCommand(id,
                new CaeManager.Application.Inbound.AccesoFisico.Presentes.CrearZona("Muelle")));
        yield return new(c.CentroId, CaeManager.Application.Inbound.AccesoFisico.Presentes.ConfigurarMatrizConcurrenciaCentroCommandHandler.NoDisponible,
            id => new CaeManager.Application.Inbound.AccesoFisico.Presentes.ConfigurarMatrizConcurrenciaCentroCommand(id, null, []));
        yield return new(c.CentroId, FormularioCentroErrores.NoDisponible,
            id => new PublicarFormularioCentroCommand(id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "es", [], [], null, null));
        yield return new(c.CentroId, FormularioCentroErrores.NoDisponible,
            id => new RetirarFormularioCentroCommand(id, Guid.NewGuid()));
        yield return new(c.CentroId, InformacionCentroErrores.CentroNoEncontrado,
            id => new PublicarInformacionCentroCommand(id, "Normas", TipoInformacionCentro.InformacionRiesgos,
                ModalidadAcuseInformacion.Leido, Pdf, "normas.pdf", _reservaGuardado));
        yield return new(_informacion.Id, InformacionCentroErrores.DocumentoNoEncontrado,
            id => new ConfigurarCuestionarioInduccionCommand(id, _informacion.VersionVigente.Id, null, 80,
                [new PreguntaInduccion("Pregunta", ["Uno", "Dos"], 0)]));
        yield return new(_informacion.Id, InformacionCentroErrores.DocumentoNoEncontrado,
            id => new PublicarVersionInformacionCentroCommand(id, Pdf, "normas.pdf", "Revisión",
                _informacion.Version, _reservaGuardado));
        yield return new(_porteroTce, ControlAccesoErrores.UsuarioNoValido,
            id => new AsignarCentrosControlAccesoCommand(id, [c.CentroId], []));
        yield return new(trabajador, CredencialAccesoErrores.NoEncontrada,
            id => new EmitirCredencialCommand(_asignacion.TenantId, id));
        yield return new(_credencial.Id, CredencialAccesoErrores.NoEncontrada,
            id => new RegenerarCredencialCommand(id, _credencial.Version));
        yield return new(_credencial.Id, CredencialAccesoErrores.NoEncontrada,
            id => new RevocarCredencialCommand(id, MotivoRevocacionCredencial.PerdidaOExtravio, _credencial.Version));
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

    private ServiceProvider ComponerAplicacion(Guid tenantId, Guid usuarioId)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = _escenario.Cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(_escenario.Cadena),
            ["Inbound:InvitacionAltaTec:Habilitada"] = "true",
            ["AltaAutonoma:Habilitada"] = "true",
            ["Smtp:UrlBasePublica"] = "https://ejemplo.test",
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), $"respuestas-inbound-{Guid.NewGuid():N}"),
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(BaseDatosPostgresDePruebas.FirmanteContextoRls);
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IClienteActivoSeleccionado, EscenarioInbound.SinSeleccion>();
        builder.Services.AddSingleton<ICurrentUserService>(Administrador(tenantId, usuarioId));
        builder.Services.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = tenantId });
        builder.Services.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuarioId)));
        builder.Services.AddSingleton<IFirmanteCredencialAcceso>(new FirmanteDePrueba(_credencial, _contrato.CentroId));
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IEmailService>(new ArnesPilotoOutbound.EspiaDeCorreo());
        // Encendida: apagada, el alta y la corrección de Trabajadores se rechazarían antes de buscar el contrato.
        builder.Services.AddSingleton(new DisponibilidadEscrituraTrabajadoresContratistas("Development", () => "true", () => null));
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
