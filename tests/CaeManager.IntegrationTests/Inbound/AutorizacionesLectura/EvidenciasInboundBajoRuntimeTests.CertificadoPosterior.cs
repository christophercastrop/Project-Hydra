using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

internal static class CertificadoPosteriorDePrueba
{
    public static async Task PrepararAsync(string cadena, bool habilitar)
    {
        await using var db = new NpgsqlConnection(cadena);
        await db.OpenAsync();
        await using var transaccion = await db.BeginTransactionAsync();
        const string firma = "public.app_inbound_certificado_aptitud_sin_pedir(uuid,uuid,uuid,uuid,uuid,date)";
        await using var existe = new NpgsqlCommand($"SELECT to_regprocedure('{firma}') IS NOT NULL", db);
        (await existe.ExecuteScalarAsync()).Should().Be(true, "la función debe proceder de la migración");
        await using var leer = new NpgsqlCommand($"SELECT pg_get_functiondef('{firma}'::regprocedure)", db);
        var sql = (string)(await leer.ExecuteScalarAsync())!;
        const string cerrado = "autorizado_dpd constant boolean := false";
        sql.Should().Contain(cerrado);
        await using var acceso = new NpgsqlCommand($"""
            SELECT to_regprocedure('public.app_inbound_certificado_aptitud_sin_pedir()') IS NULL
               AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname IN ('cae_app_runtime','cae_app_soporte','cae_app_aprovisionamiento')
                                AND has_function_privilege(oid,'{firma}','EXECUTE'))
            """, db);
        (await acceso.ExecuteScalarAsync()).Should().Be(true);
        if (habilitar)
        {
            await using var activar = new NpgsqlCommand(
                sql.Replace(cerrado, "autorizado_dpd constant boolean := true", StringComparison.Ordinal), db);
            await activar.ExecuteNonQueryAsync();
        }
        await transaccion.CommitAsync();
    }
}

public partial class EvidenciasInboundBajoRuntimeTests
{
    private async Task<Guid> SembrarConclusionAsync(ConclusionAptitud conclusion, DateOnly emision, DateOnly? vence = null)
    {
        await using var origen = Contexto(_contratista.Id, _usuarioContratista);
        var tipo = await origen.Documentos.Where(d => d.Id == _aptitudMarcada).Select(d => d.TipoDocumentoId).SingleAsync();
        var original = Documento.DeTrabajador(_ana, tipo, emision,
            vence is { } fin ? VigenciaDocumento.VenceEl(fin) : VigenciaDocumento.NoCaduca, _referenciaAptitud);
        origen.Documentos.Add(original);
        await origen.SaveChangesAsync();

        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var evidencia = EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, original.Id, _autorizacion), _tipoAptitudX,
            new(_ana, "Ana Pérez", "12345678Z"), emision, vence, true, conclusion,
            new($"{_lector.Id:N}/{Guid.NewGuid():N}.pdf", HuellaAptitud), _usuarioLector, DateTime.UtcNow);
        tce.EvidenciasInbound.Add(evidencia);
        await tce.SaveChangesAsync();
        return evidencia.Id;
    }

    private async Task RetirarEvidenciaDePruebaAsync(Guid id)
    {
        var error = await ErrorBajoRuntimeAsync($"UPDATE \"EvidenciasInbound\" SET \"EstaEliminado\" = true WHERE \"Id\" = '{id}'");
        error.Should().Be((PostgresErrorCodes.InsufficientPrivilege, (string?)null),
            "el rol de ejecución no puede dar de baja la evidencia");

        // Solo la preparación de datos usa la conexión propietaria.
        await using var db = Contexto(_lector.Id);
        (await db.EvidenciasInbound.SingleAsync(e => e.Id == id)).MarcarComoEliminado(_usuarioLector);
        await db.SaveChangesAsync();
    }

    private async Task ComprobarLecturaAsync(bool abierta)
    {
        (await ViasAsync(_aptitudMarcada, ContenidoAptitud)).Should().Be(abierta ? PorTodas : PorNinguna);
        await using var db = Contexto(_lector.Id, _usuarioLector);
        // La apertura registra su propia traza. La reserva separada de Apertura siempre devuelve 0A000.
        async Task<int> AperturasAsync() => (await AccesosEnElTenantPropietarioAsync()).Count(a =>
            a.Tipo == TipoAccesoLecturaInbound.Apertura && a.TenantId == _contratista.Id && a.TenantLectorId == _lector.Id
            && a.ContratoAccesoId == _contrato.Id && a.DocumentoId == _aptitudMarcada && a.UsuarioId == _usuarioLector);
        var antes = await AperturasAsync();
        var archivo = await new LectorDocumentosInboundEnBase(db).ArchivoAutorizadoAsync(_contrato.Id, _aptitudMarcada);
        archivo.Should().Be(abierta ? new ArchivoInboundDto(_aptitudMarcada, _contratista.Id, _referenciaAptitud, true) : null);
        (await AperturasAsync()).Should().Be(antes + (abierta ? 1 : 0));
        (await LeerCertificadoBloqueadoAsync(db, _aptitudMarcada, _referenciaAptitud)).Any().Should().Be(abierta);
        if (abierta)
            return;

        var intento = await CrearRegistro(db, db).Handle(new(_contrato.Id, _aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto,
            Vistas(_aptitudMarcada), HuellaVista: HuellaAptitud)
        { Visualizacion = new(_usuarioLector, _aptitudMarcada, HuellaAptitud) }, default);
        intento.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        db.EvidenciasInbound.Add(Conclusion(ConclusionAptitud.Apto, documento: _aptitudMarcada, meses: 1));
        var error = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
        var rechazo = error.InnerException!.InnerException.Should().BeOfType<PostgresException>().Subject;
        (rechazo.SqlState, rechazo.ConstraintName).Should().Be(("42501", "CK_EvidenciasInbound_OrigenNoDisponible"));
        await using var despues = Contexto(_lector.Id, _usuarioLector);
        (await despues.EvidenciasInbound.AnyAsync(e => e.DocumentoOrigenId == _aptitudMarcada)).Should().BeFalse();
    }

    private async Task ComprobarAptitudAsync(EstadoAptitudInbound esperado)
    {
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var resultado = await new EvaluadorAptitudInbound(db, db, db, db, Alcance()).EvaluarAsync(_contrato.CentroId, _ana, default);
        resultado.Trabajadores.Single(t => t.Dto.TrabajadorId == _ana).Dto.Estado.Should().Be(esperado);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task Certificado_posterior_solo_si_la_emision_supera_el_ultimo_no_apto(int meses, bool abierta)
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-meses));
        // La última validación es la emisión más antigua.
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-3));
        await DejarDePedirTodoAsync();
        await ComprobarAptitudAsync(EstadoAptitudInbound.NoApto);
        await ComprobarLecturaAsync(abierta);
        (await ViasAsync(_formacion, ContenidoOriginal)).Should().Be(PorNinguna);
        (await ViasAsync(_informeSinMarca, [])).Should().Be(PorNinguna);
        if (abierta)
        {
            await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.AptoConRestricciones);
            await ComprobarAptitudAsync(EstadoAptitudInbound.Apto);
            (await ViasAsync(_aptitudMarcada, ContenidoAptitud)).Should().Be(PorNinguna);
        }
    }

    [Fact]
    public async Task Certificado_posterior_el_bloqueo_no_amplia_el_destinatario_del_original()
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-2));
        await DejarDePedirTodoAsync();
        await ComprobarAptitudAsync(EstadoAptitudInbound.NoApto);
        await ComprobarLecturaAsync(true);

        // Solo la base desechable de la prueba simula la fase de subida específica de CA-17.
        await using (var propietario = Contexto(_contratista.Id))
            await LecturaInboundBajoRuntimeTests.AdmitirEspecificosEnPruebaAsync(propietario);
        await using var origen = Contexto(_contratista.Id, _usuarioContratista);
        var tipo = await origen.Documentos.Where(d => d.Id == _aptitudMarcada).Select(d => d.TipoDocumentoId).SingleAsync();
        Documento Para(Guid tenant, Guid centro) => Documento.DeTrabajador(_ana, tipo, _hoy, VigenciaDocumento.NoCaduca,
            _referenciaAptitud, autor: AutorVersionDocumento.Persona(_usuarioContratista, _usuarioContratista),
            destinatario: new DestinatarioDocumento(tenant, centro));
        var propio = Para(_lector.Id, _contrato.CentroId);
        var otroCentro = Para(_lector.Id, Guid.NewGuid());
        var otroTenant = Para(_otro.Id, _contrato.CentroId);
        origen.Documentos.AddRange(propio, otroCentro, otroTenant);
        await origen.SaveChangesAsync();

        await using var db = Contexto(_lector.Id, _usuarioLector);
        var lector = new CaeManager.Infrastructure.Inbound.Autorizacion.LectorDocumentosInboundEnBase(db);
        foreach (var cadena in new[] { false, true })
        {
            var visibles = (await lector.DocumentosAutorizadosAsync([_contrato.Id], cadena, default))[_contrato.Id];
            visibles.Single(d => d.DocumentoId == propio.Id).AmbitoOriginal.Should().Be(AmbitoDocumentoRequisito.EspecificoCentro);
            visibles.Should().NotContain(d => d.DocumentoId == otroCentro.Id || d.DocumentoId == otroTenant.Id);
        }
        foreach (var ajeno in new[] { otroCentro.Id, otroTenant.Id })
        {
            (await ViasAsync(ajeno, ContenidoAptitud)).Should().Be(PorNinguna);
            (await LeerCertificadoBloqueadoAsync(db, ajeno, _referenciaAptitud)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Certificado_posterior_sin_bloqueo_no_se_lee_aunque_la_excepcion_este_habilitada()
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await DejarDePedirTodoAsync();
        await ComprobarLecturaAsync(false);
    }

    [Theory]
    [InlineData(2, -1, false)]
    [InlineData(2, 0, true)]
    [InlineData(13, 30, false)]
    [InlineData(13, null, false)]
    [InlineData(2, null, true)]
    public async Task Certificado_posterior_respeta_la_vigencia_historica_sin_tolerancia(int meses, int? dias, bool abierta)
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await ExigirElCertificadoAsync();
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-meses), dias is { } d ? _hoy.AddDays(d) : null);
        await DejarDePedirTodoAsync();
        await ComprobarAptitudAsync(abierta ? EstadoAptitudInbound.NoApto : EstadoAptitudInbound.Apto);
        await ComprobarLecturaAsync(abierta);
    }

    [Theory]
    [InlineData(ConclusionAptitud.Apto, 3, 10, true)]
    [InlineData(ConclusionAptitud.Apto, 2, -1, true)]
    [InlineData(ConclusionAptitud.Apto, 2, null, true)]
    [InlineData(ConclusionAptitud.Apto, 2, 0, false)]
    [InlineData(ConclusionAptitud.AptoConRestricciones, 2, 1, false)]
    public async Task Certificado_posterior_el_relevo_se_recalcula_al_retirar_el_favorable(
        ConclusionAptitud conclusion, int meses, int? dias, bool abierta)
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-3));
        var favorable = await SembrarConclusionAsync(conclusion, _hoy.AddMonths(-meses), dias is { } d ? _hoy.AddDays(d) : null);
        await DejarDePedirTodoAsync();
        await ComprobarAptitudAsync(abierta ? EstadoAptitudInbound.NoApto : EstadoAptitudInbound.Apto);
        await ComprobarLecturaAsync(abierta);
        await RetirarEvidenciaDePruebaAsync(favorable);
        await ComprobarAptitudAsync(EstadoAptitudInbound.NoApto);
        await ComprobarLecturaAsync(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Certificado_posterior_la_correccion_solo_cierra_al_quedar_aceptada(bool aceptada)
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await using (var migrador = ContextoDeMigracion())
            (await migrador.Database.GetAppliedMigrationsAsync()).Should().Contain("20261229030000_AbreEscrituraCertificadosInbound");
        var documento = await OtroOriginalAsync();
        var inicial = await ConclusionAsync(ConclusionAptitud.NoApto, rechazada: true, documento: documento);
        var intermedia = await ConclusionAsync(ConclusionAptitud.Apto, rechazada: true, corrige: inicial, documento: documento);
        await ConclusionAsync(ConclusionAptitud.Apto, rechazada: !aceptada, corrige: intermedia, documento: documento);
        await DejarDePedirTodoAsync();
        await ComprobarAptitudAsync(aceptada ? EstadoAptitudInbound.Apto : EstadoAptitudInbound.NoApto);
        await ComprobarLecturaAsync(!aceptada);
    }

    [Theory]
    [InlineData("mismo centro", true)]
    [InlineData("otro centro", false)]
    [InlineData("otro cliente empresarial", false)]
    [InlineData("otro tenant propietario", false)]
    [InlineData("otro trabajador", false)]
    public async Task Certificado_posterior_un_contrato_finalizado_solo_aporta_el_bloqueo_de_la_misma_persona_y_centro(
        string caso, bool abierta)
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await RegistrarAsync(_formacion, _tipoFormacionX);
        await using (var db = Contexto(_lector.Id))
        {
            var centro = _contrato.CentroId;
            var cliente = _cliente;
            if (caso == "otro cliente empresarial")
            {
                var empresa = new Empresa("Segundo Cliente empresarial", "B12345674");
                db.Empresas.Add(empresa);
                cliente = empresa.Id;
            }
            if (caso is "otro centro" or "otro cliente empresarial")
            {
                var segundo = new Centro(cliente, cliente, "Segundo Centro");
                db.Centros.Add(segundo);
                centro = segundo.Id;
                await db.SaveChangesAsync();
            }
            var origen = caso == "otro tenant propietario" ? _otro.Id : _contratista.Id;
            var anterior = ContratoAcceso.Crear(cliente, centro, _contrato.EmpresaContratistaId, _hoy.AddYears(-1), null, null);
            anterior.VincularTenantContratista(origen);
            anterior.Finalizar(_hoy.AddDays(-20));
            db.ContratosAcceso.Add(anterior);
            await db.SaveChangesAsync();
            // Historia de otro contrato. Conservar el resto de identificadores incluso en las variantes de aislamiento.
            db.EvidenciasInbound.Add(Conclusion(ConclusionAptitud.NoApto, contrato: anterior.Id, tenantOrigen: origen,
                trabajador: caso == "otro trabajador" ? Guid.NewGuid() : _ana, documento: Guid.NewGuid()));
            await db.SaveChangesAsync();
        }
        await DejarDePedirTodoAsync();
        await ComprobarAptitudAsync(abierta ? EstadoAptitudInbound.NoApto : EstadoAptitudInbound.Apto);
        await ComprobarLecturaAsync(abierta);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Certificado_posterior_un_no_aplica_vigente_exime_al_trabajador_o_al_contrato(bool individual)
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-2));
        await using (var db = Contexto(_lector.Id, _usuarioLector))
        {
            var requisito = await db.RequisitosPlantilla.SingleAsync(r => r.TipoDocumentoId == _tipoAptitudX);
            await EximirCertificadoAsync(db, _contrato.Id, requisito, individual ? _ana : null);
        }
        await ComprobarAptitudAsync(EstadoAptitudInbound.Apto);
        await ComprobarLecturaAsync(false);
    }

    [Fact]
    public async Task Certificado_posterior_cuenta_la_exencion_de_otro_contrato_solo_con_asignacion_confirmada()
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-2));
        await DejarDePedirTodoAsync();
        Guid otro;
        await using (var db = Contexto(_lector.Id))
        {
            var actividad = new ActividadCatalogo("f93-montaje", "Montaje");
            db.CatalogoActividades.Add(actividad);
            var contrato = ContratoAcceso.Crear(_cliente, _contrato.CentroId, _contrato.EmpresaContratistaId,
                _hoy.AddDays(-5), null, null);
            contrato.VincularTenantContratista(_contratista.Id);
            db.ContratosAcceso.Add(contrato);
            await db.SaveChangesAsync();
            otro = contrato.Id;
            db.ActividadesContrato.Add(ActividadContrato.Anadir(otro, actividad, _usuarioLector));
            var plantilla = PlantillaRequisitos.ParaActividad(actividad);
            var tipo = await db.TiposDocumento.SingleAsync(t => t.Id == _tipoAptitudX);
            var requisito = plantilla.AnadirRequisito(tipo, null, PedidosDelCentroDePrueba.SinBloquear);
            db.PlantillasRequisitos.Add(plantilla);
            await db.SaveChangesAsync();
            await EximirCertificadoAsync(db, otro, requisito, _ana);
        }
        await using (var origen = Contexto(_contratista.Id, _usuarioContratista))
        {
            origen.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, otro, _contrato.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await origen.SaveChangesAsync();
        }
        await ComprobarAptitudAsync(EstadoAptitudInbound.NoApto);
        await ComprobarLecturaAsync(true);
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);
        await ComprobarAptitudAsync(EstadoAptitudInbound.Apto);
        await ComprobarLecturaAsync(false);
    }

    private async Task EximirCertificadoAsync(CaeManagerDbContext db, Guid contrato, RequisitoPlantilla requisito, Guid? persona)
    {
        var tipo = new TipoDocumento("Respaldo de excepción", null, false, 5, AmbitoAplicacion.Empresa);
        db.TiposDocumento.Add(tipo);
        var respaldo = Documento.DeEmpresa(_cliente, tipo.Id, _hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
        db.Documentos.Add(respaldo);
        await db.SaveChangesAsync();
        db.ExcepcionesRequisito.Add(ExcepcionRequisito.Marcar(contrato, requisito, persona, "Visita temporal",
            "Ana Ruiz", "Dirección de PRL", respaldo.Id, _usuarioLector, _hoy, null, _hoy));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Certificado_posterior_sigue_exigiendo_consentimiento_y_el_tenant_lector_del_contrato()
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-2));
        await DejarDePedirTodoAsync();
        await ComprobarLecturaAsync(true);
        await using (var otro = Contexto(_otro.Id, _usuarioOtro))
        {
            var lector = new CaeManager.Infrastructure.Inbound.Autorizacion.LectorDocumentosInboundEnBase(otro);
            (await lector.DocumentosAutorizadosAsync(_contrato.Id)).Should().BeEmpty();
            (await lector.ArchivoAutorizadoAsync(_contrato.Id, _aptitudMarcada)).Should().BeNull();
        }
        await using (var origen = Contexto(_contratista.Id, _usuarioContratista))
        {
            var consentimiento = await origen.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
            await origen.SaveChangesAsync();
        }
        (await ViasAsync(_aptitudMarcada, ContenidoAptitud)).Should().Be(PorNinguna);
        await using var db = Contexto(_lector.Id, _usuarioLector);
        (await LeerCertificadoBloqueadoAsync(db, _aptitudMarcada, _referenciaAptitud)).Should().BeEmpty();
    }

    [Fact]
    public async Task Certificado_posterior_la_validacion_recomprueba_el_bloqueo_despues_de_esperar_el_original()
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        var negativo = await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-3));
        await DejarDePedirTodoAsync();
        await ComprobarLecturaAsync(true);
        await using var lector = Contexto(_lector.Id, _usuarioLector);
        var resultado = await CambiarMientrasEsperaElBloqueoAsync(
            () => LeerCertificadoBloqueadoAsync(lector, _aptitudMarcada, _referenciaAptitud),
            _ => RetirarEvidenciaDePruebaAsync(negativo), documento: _aptitudMarcada);
        resultado.Should().BeEmpty();
        await ComprobarLecturaAsync(false);
    }

    [Fact]
    public async Task Certificado_posterior_el_corte_de_reincorporacion_impide_que_un_favorable_sin_subida_levante_el_bloqueo()
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-3));
        await SembrarConclusionAsync(ConclusionAptitud.Apto, _hoy.AddMonths(-2), _hoy.AddDays(10));
        await DejarDePedirTodoAsync();
        await ComprobarAptitudAsync(EstadoAptitudInbound.Apto);
        await ComprobarLecturaAsync(false);
        await using (var db = Contexto(_lector.Id, _usuarioLector))
        {
            var contrato = await db.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato.Id);
            var otra = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
            db.Empresas.Add(otra);
            contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-6));
            await db.SaveChangesAsync();
            var corte = DateTime.UtcNow.AddDays(-2);
            contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(-3), _usuarioLector, corte.AddDays(-1));
            await db.SaveChangesAsync();
            contrato.AnadirParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(-2),
                TratamientoRequisitosReingreso.Rechazar, _usuarioLector, corte);
            await db.SaveChangesAsync();
        }
        await ComprobarAptitudAsync(EstadoAptitudInbound.NoApto);
        await ComprobarLecturaAsync(true);
    }

    [Theory]
    [InlineData(true, 1, false)]
    [InlineData(true, 6, true)]
    [InlineData(false, 1, false)]
    [InlineData(false, 6, true)]
    public async Task Certificado_posterior_respeta_el_ultimo_ajuste_del_contrato(bool modificar, int meses, bool abierta)
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-3));
        await using (var db = Contexto(_lector.Id))
        {
            var tipo = await db.TiposDocumento.SingleAsync(t => t.Id == _tipoAptitudX);
            if (modificar)
            {
                var requisito = await db.RequisitosPlantilla.SingleAsync(r => r.TipoDocumentoId == _tipoAptitudX);
                db.AjustesRequisitoContrato.Add(AjusteRequisitoContrato.Modificar(_contrato.Id, requisito, tipo,
                    new(ModoVigenciaRequisito.Fija, meses, null, null), "Vigencia del contrato", _usuarioLector, _hoy, null, _hoy));
                await db.SaveChangesAsync();
                await PedidosDelCentroDePrueba.RetirarAsync(db, _contrato.CentroId);
            }
            else
            {
                await PedidosDelCentroDePrueba.BorrarAsync(db, _contrato.CentroId);
                db.AjustesRequisitoContrato.Add(AjusteRequisitoContrato.Incluir(_contrato.Id, tipo,
                    new(ModoVigenciaRequisito.Fija, meses, null, true, TiposContratacion.Todos, false, null,
                        AmbitoDocumentoRequisito.GeneralTec), "Vigencia del contrato", _usuarioLector,
                    _hoy.AddDays(-3), _hoy.AddDays(-1), _hoy.AddDays(-3)));
                await db.SaveChangesAsync();
            }
        }
        await ComprobarAptitudAsync(abierta ? EstadoAptitudInbound.NoApto : EstadoAptitudInbound.Apto);
        await ComprobarLecturaAsync(abierta);
    }

    [Fact]
    public async Task Certificado_posterior_no_abre_si_el_bloqueo_solo_procedia_de_una_equivalencia_retirada()
    {
        await CertificadoPosteriorDePrueba.PrepararAsync(_cadena, true);
        await using (var db = Contexto(_lector.Id))
        {
            await PedidosDelCentroDePrueba.BorrarAsync(db, _contrato.CentroId);
            await PedidosDelCentroDePrueba.PedirAsync(db, _contrato.CentroId, PedidosDelCentroDePrueba.Formacion);
            var aptitud = await db.TiposDocumento.SingleAsync(t => t.Id == _tipoAptitudX);
            var formacion = await db.RequisitosPlantilla.SingleAsync(r => r.TipoDocumentoId == _tipoFormacionX);
            db.EquivalenciasDocumentales.Add(EquivalenciaDocumental.Crear(aptitud, formacion));
            await db.SaveChangesAsync();
        }
        await SembrarConclusionAsync(ConclusionAptitud.NoApto, _hoy.AddMonths(-2));
        await DejarDePedirTodoAsync();
        await ComprobarAptitudAsync(EstadoAptitudInbound.NoApto);
        await ComprobarLecturaAsync(true);
        await using (var db = Contexto(_lector.Id, _usuarioLector))
        {
            (await db.EquivalenciasDocumentales.SingleAsync(e => e.TipoDocumentoId == _tipoAptitudX)).Retirar();
            await db.SaveChangesAsync();
        }
        await ComprobarAptitudAsync(EstadoAptitudInbound.Apto);
        await ComprobarLecturaAsync(false);
    }
}
