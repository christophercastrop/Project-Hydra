using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using System.Data.Common;
using CaeManager.IntegrationTests.Operaciones;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Asignaciones confirmables, PR 2, bajo <c>cae_app_runtime</c> con contexto firmado: <c>app_inbound_tce_decidir_asignacion</c>
/// (el Tenant TCE confirma o rechaza la asignación de un Trabajador del Tenant TEC, con el cupo del contrato) y
/// <c>app_inbound_tec_cupo_contrato</c> (el Tenant TEC lee ese cupo). TCE es el Tenant del Cliente empresarial y dueño del
/// contrato de acceso; TEC, el Tenant de la Empresa contratista, propietario de los Trabajadores, sus Documentos y las
/// asignaciones; OTRO_TCE, un tercer Tenant con su propio contrato vinculado con TEC. La siembra deja la lectura abierta
/// salvo C4: las tres asignaciones de TEC al contrato de TCE nacen sin confirmar, y cada prueba decide.
/// </summary>
public class DecisionAsignacionesTceBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Tenant _otroTce = new("Tenant de otro Cliente empresarial");
    private readonly Guid _gestorTce = Guid.NewGuid();
    private readonly Guid _adminTec = Guid.NewGuid();
    private readonly Guid _adminOtroTce = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private const string Pagador = "cus_PagadorDecisionAsignacionesTce";

    private Guid _contrato;
    private Guid _propiaTce;
    private Guid _contratistaEnTce;
    private Guid _deOtroTce;
    private Guid _ana;
    private Guid _luis;
    private Guid _eva;
    private Guid _anaEnOtroTce;
    private Guid _trabajadorLuis;
    private Guid _trabajadorEva;
    private Guid _deEmpresa;
    private Guid _deAna;
    private Guid _deLuis;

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

            var propia = new Empresa("Cliente empresarial propia", "B10380186");
            var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(propia, contratistaLocal);
            var centro = new Centro(propia.Id, propia.Id, "Centro de trabajo");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(propia.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            _contrato = contrato.Id;
            (_propiaTce, _contratistaEnTce) = (propia.Id, contratistaLocal.Id);
        }

        await using (var contexto = Contexto(_otroTce.Id))
        {
            var propia = new Empresa("Empresa propia de OTRO_TCE", "B10380210");
            var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(propia, contratistaLocal);
            var centro = new Centro(propia.Id, propia.Id, "Centro de OTRO_TCE");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(propia.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            _deOtroTce = contrato.Id;
        }

        Guid empresaTec, ana, luis, eva;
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

            var trabajadores = new[]
            {
                Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z"),
                Trabajador.DeEmpresa(propia.Id, "Luis", "García", "00000000T"),
                Trabajador.DeEmpresa(propia.Id, "Eva", "Ruiz", "00000001R"),
            };
            contexto.Trabajadores.AddRange(trabajadores);
            await contexto.SaveChangesAsync();
            (ana, luis, eva) = (trabajadores[0].Id, trabajadores[1].Id, trabajadores[2].Id);
            (_trabajadorLuis, _trabajadorEva) = (luis, eva);

            var documentos = new[]
            {
                Documento.DeEmpresa(propia.Id, deEmpresa.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/empresa.pdf"),
                Documento.DeTrabajador(ana, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/ana.pdf"),
                Documento.DeTrabajador(luis, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/luis.pdf"),
            };
            contexto.Documentos.AddRange(documentos);
            // Con la línea Inbound también en TEC: lo que le impide decidir es el Tenant del contrato, no la línea.
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            (_deEmpresa, _deAna, _deLuis) = (documentos[0].Id, documentos[1].Id, documentos[2].Id);
        }

        // TEC, bajo el runtime: consiente, confirma a TCE y a OTRO_TCE, y asigna. Las asignaciones nacen sin confirmar.
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            contexto.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(
                _adminTec, "v1", DateTime.UtcNow, empresaTec));
            contexto.ConfirmacionesTenantTce.AddRange(
                ConfirmacionTenantTce.Confirmar(_tce.Id, _adminTec, DateTime.UtcNow),
                ConfirmacionTenantTce.Confirmar(_otroTce.Id, _adminTec, DateTime.UtcNow));
            var centro = await CentroDelContratoAsync(_contrato);
            AsignacionTrabajadorContratoAcceso Asignar(Guid tce, Guid contrato, Guid centroId, Guid trabajador)
            {
                var a = AsignacionTrabajadorContratoAcceso.Asignar(tce, contrato, centroId, trabajador, _adminTec, DateTime.UtcNow);
                contexto.AsignacionesTrabajadorContratoAcceso.Add(a);
                return a;
            }

            _ana = Asignar(_tce.Id, _contrato, centro, ana).Id;
            _luis = Asignar(_tce.Id, _contrato, centro, luis).Id;
            _eva = Asignar(_tce.Id, _contrato, centro, eva).Id;
            _anaEnOtroTce = Asignar(_otroTce.Id, _deOtroTce, await CentroDelContratoAsync(_deOtroTce), ana).Id;
            await contexto.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task El_Tenant_TCE_confirma_y_rechaza_y_la_lectura_C4_sigue_a_la_decision()
    {
        await LeeAsync([_deEmpresa]);

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("Confirmada");
        var (estado, decidida) = await EstadoAsync(_ana);
        estado.Should().Be("Confirmada");
        decidida.Should().NotBeNull();
        await LeeAsync([_deEmpresa, _deAna]);

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("SinCambios");
        (await EstadoAsync(_ana)).DecididaEnUtc.Should().Be(decidida, "una decisión repetida no se vuelve a fechar");

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: false)).Should().Be("RechazadaTrasConfirmar");
        (await EstadoAsync(_ana)).Estado.Should().Be("Rechazada");
        await LeeAsync([_deEmpresa]);
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: false)).Should().Be("SinCambios");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("YaRechazada");
        (await EstadoAsync(_ana)).Estado.Should().Be("Rechazada");

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: false)).Should().Be("Rechazada");
        await LeeAsync([_deEmpresa]);
    }

    [Theory]
    [InlineData("Cancelado")]
    [InlineData("Finalizado")]
    [InlineData("Suspendido finalizado")]
    [InlineData("Rechazado")]
    [InlineData("Participación retirada")]
    [InlineData("Par rechazado")]
    public async Task La_base_y_el_comando_impiden_confirmar_pero_permiten_rechazar(string caso)
    {
        switch (caso)
        {
            case "Cancelado":
                await EjecutarComoPropietarioAsync(
                    """UPDATE public."ContratosAcceso" SET "Estado" = 'Cancelado' WHERE "Id" = @id""", _contrato);
                break;
            case "Rechazado":
                // A-6 ampliada (2026-12-12): el contrato Rechazado por el Tenant TEC tampoco admite confirmaciones nuevas.
                await EjecutarComoPropietarioAsync(
                    """UPDATE public."ContratosAcceso" SET "Estado" = 'Rechazado' WHERE "Id" = @id""", _contrato);
                break;
            case "Finalizado":
                (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: true)).Should().Be("Confirmada");
                await using (var contexto = Contexto(_tce.Id))
                {
                    var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
                    contrato.Finalizar(_hoy.AddDays(2), _hoy);
                    await contexto.SaveChangesAsync();
                }
                break;
            case "Suspendido finalizado":
                // La columna se queda en Suspendido con el cierre real (EstadoContratoAcceso): solo FechaCierreReal lo bloquea.
                await using (var contexto = Contexto(_tce.Id))
                {
                    var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
                    contrato.Suspender();
                    contrato.Finalizar(_hoy.AddDays(2), _hoy);
                    await contexto.SaveChangesAsync();
                }
                break;
            case "Participación retirada":
                await EjecutarComoPropietarioAsync(
                    """
                    UPDATE public."ParticipacionesContratoAcceso"
                       SET "Estado" = 'Retirada', "FechaRetirada" = (now() AT TIME ZONE 'Europe/Madrid')::date,
                           "RetiradaPorUsuarioId" = @usuario, "RetiradaEnUtc" = now()
                     WHERE "ContratoAccesoId" = @id AND "Estado" = 'Activa'
                    """, _contrato, ("usuario", _gestorTce));
                break;
            case "Par rechazado":
                await using (var contexto = Contexto(_tec.Id, _adminTec))
                {
                    var vigente = await contexto.ConfirmacionesTenantTce.SingleAsync(c => c.TenantTceId == _tce.Id);
                    var rechazo = vigente.CambiarDecision(_adminTec, DateTime.UtcNow);
                    await contexto.SaveChangesAsync();
                    contexto.ConfirmacionesTenantTce.Add(rechazo);
                    await contexto.SaveChangesAsync();
                }
                break;
        }

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true, superarCupo: true))
            .Should().Be("NoEncontrada");
        var confirmar = new DecidirAsignacionTrabajadorCommand(_contrato, _ana, DecisionAsignacionTrabajador.Confirmar, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        (await HandlerAsync(h => h.Handle(confirmar, default))).Error.Should().Be(DecisionAsignacionTrabajadorErrores.NoEncontrada);
        (await EstadoAsync(_ana)).Estado.Should().Be("PendienteDeConfirmar");
        (await EstadoAsync(_ana)).DecididaEnUtc.Should().BeNull();
        (await AuditoriasAsync(_tce.Id)).Should().Be(0);

        var rechazar = confirmar with { Decision = DecisionAsignacionTrabajador.Rechazar };
        (await HandlerAsync(h => h.Handle(rechazar, default))).Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Rechazada);
        (await EstadoAsync(_ana)).Estado.Should().Be("Rechazada");
        if (caso == "Finalizado")
            await LeeAsync([_deEmpresa, _deLuis]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Solo_el_seguro_del_Tenant_TEC_de_la_Participacion_vigente_convierte_el_pendiente_en_aviso(bool propio)
    {
        var tipo = new TipoDocumento("Seguro de responsabilidad civil", null, false, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        await using (var escritura = Contexto(_tce.Id))
        {
            var contrato = await escritura.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato);
            var otra = Empresa.CrearComoContraparte("Cimentaciones Cinca", "B10380210");
            escritura.Empresas.Add(otra);
            escritura.TiposDocumento.Add(tipo);
            await escritura.SaveChangesAsync();
            contrato.AnadirParticipacion(otra.Id, _hoy);
            var plantilla = PlantillaRequisitos.ParaCentro(contrato.CentroId);
            plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
                ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            escritura.PlantillasRequisitos.Add(plantilla);
            // Una procedencia sin vínculo es posible en la evidencia. La segunda Participación sigue sin Tenant TEC.
            escritura.EvidenciasInbound.Add(EvidenciaInbound.Registrar(
                new EvidenciaInbound.Procedencia(_contrato, propio ? _tec.Id : Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
                tipo.Id, new EvidenciaInbound.Sujeto(null, "Empresa de origen", null), _hoy.AddDays(-2), _hoy.AddDays(7),
                false, null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
                _gestorTce, DateTime.UtcNow));
            await escritura.SaveChangesAsync();
        }

        await using var contexto = Contexto(_tce.Id, _gestorTce);
        using var servicios = new ServiceCollection()
            .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaInboundVigenteQueryHandler(
                contexto, new TenantActualAmbiental { TenantId = _tce.Id }, TimeProvider.System))
            .BuildServiceProvider();
        var usuario = new CurrentUserServiceFalso(_gestorTce, Roles.GestorCae, tenantOrigenId: _tce.Id);
        var reclamacion = await new ObtenerReclamacionRequisitosInboundQueryHandler(
            contexto, contexto, contexto, contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(), new PuertaQuePermite(),
            usuario, new Mediator(servicios), new CaeManager.Application.Common.InvalidadorAlcanceInerte())
            .Handle(new ObtenerReclamacionRequisitosInboundQuery(), CancellationToken.None)
            ?? throw new InvalidOperationException("Con línea Inbound vigente se esperaba una reclamación.");

        reclamacion.ParticipacionesSinValorar.Should().Be(1, "la segunda Participación sigue sin vínculo con un Tenant TEC");
        var empresa = reclamacion.EmpresasContratistas.Should().ContainSingle().Which;
        empresa.EmpresaContratistaId.Should().Be(_contratistaEnTce);
        if (propio)
        {
            empresa.Pendientes.Should().BeEmpty();
            empresa.Avisos.Should().ContainSingle().Which.Ola.Should().Be(OlaAvisoVencimientoInbound.Dias7);
        }
        else
        {
            empresa.Avisos.Should().BeEmpty();
            empresa.Pendientes.Should().ContainSingle().Which.TipoDocumentoId.Should().Be(tipo.Id);
            var hilo = new Conversacion("Seguro", empresaId: _contratistaEnTce);
            var mensaje = new Mensaje(hilo.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "remitente", "seguro", DateTime.UtcNow);
            var adjunto = new AdjuntoMensaje(mensaje.Id, "seguro.pdf", "application/pdf", 200, "ficticio");
            adjunto.RegistrarIngesta(DateTime.UtcNow.AddSeconds(-1));
            contexto.AddRange(hilo, mensaje, adjunto);
            await contexto.SaveChangesAsync();
            var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
            var alcance = new AlcanceDatosServiceFalso();
            var politica = new LecturaDeAdjuntoRevocable(new PoliticaNotaInterna(usuario, new SinSesionPrivilegiada(), tenant));
            using var serviciosAdjunto = new ServiceCollection()
                .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaInboundVigenteQueryHandler(
                    contexto, tenant, TimeProvider.System))
                .AddSingleton<IRequestHandler<ObtenerProcedenciaAdjuntoQuery, ProcedenciaAdjuntoDto?>>(
                    new ObtenerProcedenciaAdjuntoQueryHandler(contexto, alcance, usuario, politica, tenant, TimeProvider.System))
                .BuildServiceProvider();
            var asistencia = new ObtenerPreviaAportacionAsistidaQueryHandler(
                contexto, contexto, contexto, contexto, contexto, contexto, alcance, new PuertaQuePermite(),
                new Mediator(serviciosAdjunto), new CaeManager.Application.Common.InvalidadorAlcanceInerte(), usuario,
                new ActorFijo(ActorAuditoria.Normal(_gestorTce)), TimeProvider.System);
            var consulta = new ObtenerPreviaAportacionAsistidaQuery(_contrato, _contratistaEnTce, tipo.Id)
            {
                Adjunto = new ReferenciaAdjuntoRecibido(hilo.Id, adjunto.Id, adjunto.Version)
            };
            var resultado = await asistencia.Handle(consulta, default);
            resultado!.Procedencia!.MensajeId.Should().Be(mensaje.Id);
            politica.LecturasRestantes = 2;
            (await asistencia.Handle(consulta, default)).Should().BeNull();
            politica.LecturasRestantes = int.MaxValue;
            adjunto.FijarDestino(null, _contratistaEnTce, null);
            await contexto.SaveChangesAsync();
            (await asistencia.Handle(consulta, default)).Should().BeNull();
        }
    }

    [Fact]
    public async Task Avisos_de_vigencia_se_descartan_al_renovar_y_el_cierre_solo_propone_la_participacion_vinculada()
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
        contrato.Actualizar(_hoy.AddDays(10), CambioNotasContrato.Conservar, _gestorTce, DateTime.UtcNow);
        await contexto.SaveChangesAsync();
        using var servicios = new ServiceCollection()
            .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaInboundVigenteQueryHandler(
                contexto, new TenantActualAmbiental { TenantId = _tce.Id }, TimeProvider.System))
            .BuildServiceProvider();
        var usuario = new CurrentUserServiceFalso(_gestorTce, Roles.GestorCae, tenantOrigenId: _tce.Id);
        var avisos = new ObtenerAvisosVigenciaContratoQueryHandler(contexto, new AlcanceDatosServiceFalso(),
            new PuertaQuePermite(), new Mediator(servicios), new CaeManager.Application.Common.InvalidadorAlcanceInerte(), usuario);
        var inicial = new ObtenerAvisosVigenciaContratoQuery(_contrato, contrato.Version);
        (await avisos.Handle(inicial, default))!.Propuestas.Should().HaveCount(2);
        var prevision = new ObtenerPrevisionRenovacionInboundQueryHandler(contexto, contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), new PuertaQuePermite(), new Mediator(servicios),
            new CaeManager.Application.Common.InvalidadorAlcanceInerte(), usuario);
        (await prevision.Handle(new(_contrato, _hoy.AddDays(60)), default))!.Version.Should().Be(contrato.Version);

        contrato.Renovar(_hoy.AddDays(60), _gestorTce, DateTime.UtcNow);
        await contexto.SaveChangesAsync();
        (await avisos.Handle(inicial, default)).Should().BeNull();
        (await avisos.Handle(new(_contrato, contrato.Version), default)).Should().BeNull();
        contrato.Finalizar(_hoy, _hoy);
        await contexto.SaveChangesAsync();
        var cierre = await avisos.Handle(new(_contrato, contrato.Version), default);
        cierre!.Motivo.Should().Be(MotivoAvisoVigenciaContrato.CierreAnticipado);
        cierre.Propuestas.Should().ContainSingle().Which.Destino.Should().Be(DestinoAvisoVigenciaContrato.EmpresaParticipante);
    }

    [Fact]
    public async Task Informe_de_cumplimiento_distingue_asignacion_confirmada_sin_evidencias_de_una_pendiente()
    {
        var centro = await CentroDelContratoAsync(_contrato);
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        var tipo = new TipoDocumento("Formación de acceso", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();
        var plantilla = PlantillaRequisitos.ParaCentro(centro);
        plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)
        { BloqueaPago = true });
        contexto.PlantillasRequisitos.Add(plantilla);
        await contexto.SaveChangesAsync();
        using var servicios = new ServiceCollection()
            .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaInboundVigenteQueryHandler(
                contexto, new TenantActualAmbiental { TenantId = _tce.Id }, TimeProvider.System))
            .BuildServiceProvider();
        var handler = new ObtenerInformeCumplimientoInboundQueryHandler(contexto, contexto, contexto, contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), new PuertaQuePermite(),
            new CurrentUserServiceFalso(_gestorTce, Roles.GestorCae, tenantOrigenId: _tce.Id),
            new Mediator(servicios), new CaeManager.Application.Common.InvalidadorAlcanceInerte());
        var previa = await handler.Handle(new(), default);
        var reclamacion = new ObtenerReclamacionRequisitosInboundQueryHandler(
            contexto, contexto, contexto, contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(),
            new PuertaQuePermite(), new CurrentUserServiceFalso(_gestorTce, Roles.GestorCae, tenantOrigenId: _tce.Id),
            new Mediator(servicios), new CaeManager.Application.Common.InvalidadorAlcanceInerte());
        var listado = new ObtenerReclamacionRequisitosInboundQuery(Modo: ModoAvisosVencimientoInbound.Proximos30Dias);
        var pago = new ObtenerPreviaDocumentalPagoQueryHandler(contexto, contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), new PuertaQuePermite(),
            new CurrentUserServiceFalso(_gestorTce, Roles.GestorCae, tenantOrigenId: _tce.Id),
            new Mediator(servicios), new CaeManager.Application.Common.InvalidadorAlcanceInerte());
        var participacion = (await contexto.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
            .SingleAsync(c => c.Id == _contrato)).Participaciones.Single().Id;
        var consultaPago = new ObtenerPreviaDocumentalPagoQuery(centro, _contrato, participacion);
        (await pago.Handle(consultaPago, default))!.SinAcreditar.Should().Be(0);
        (await reclamacion.Handle(listado, default))!.Comprobaciones.Should().BeEmpty();
        previa!.Total.Should().Be(RecuentoCumplimientoInbound.Cero);
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: true)).Should().Be("Confirmada");
        var informe = await handler.Handle(new(), default);
        informe!.Total.Should().Be(new RecuentoCumplimientoInbound(0, 0, 0, 1));
        (await pago.Handle(consultaPago, default))!.SinAcreditar.Should().Be(1);
        informe.Centros.Single(c => c.CentroId == centro).EmpresasContratistas.Single().TrabajadoresConfirmados.Should().Be(1);
        var lectura = (await reclamacion.Handle(listado, default))!;
        lectura.Comprobaciones.Should().ContainSingle().Which.Should().Be(
            new ComprobacionDocumentalInboundDto(centro, _contrato, _contratistaEnTce, 1, 1, 0, "Empresa contratista"));
        lectura.EmpresasContratistas.Should().BeEmpty();
        (await contexto.EvidenciasInbound.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Informe_y_reclamacion_siguen_la_asignacion_del_contrato_incluso_tras_la_reincorporacion()
    {
        var centro = await CentroDelContratoAsync(_contrato);
        var otro = ContratoAcceso.Crear(_propiaTce, centro, _contratistaEnTce, _hoy.AddDays(-5), null, null);
        otro.VincularTenantContratista(_tec.Id);
        await using (var contexto = Contexto(_tce.Id))
        {
            contexto.ContratosAcceso.Add(otro);
            await contexto.SaveChangesAsync();
        }

        Guid ana;
        var luisEnOtro = AsignacionTrabajadorContratoAcceso.Asignar(
            _tce.Id, otro.Id, centro, _trabajadorLuis, _adminTec, DateTime.UtcNow);
        await using (var tec = Contexto(_tec.Id, _adminTec))
        {
            ana = (await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == _ana)).TrabajadorId;
            tec.AsignacionesTrabajadorContratoAcceso.Add(luisEnOtro);
            await tec.SaveChangesAsync();
        }

        await SembrarEvidenciasRechazadasAsync(centro, ana, otro.Id);
        (await DecidirAsync(_otroTce.Id, _adminOtroTce, _deOtroTce, _anaEnOtroTce, confirmar: true)).Should().Be("Confirmada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _eva, confirmar: false)).Should().Be("Rechazada");
        (await DecidirAsync(_tce.Id, _gestorTce, otro.Id, luisEnOtro.Id, confirmar: true)).Should().Be("Confirmada");

        // Ana solo está confirmada en otro Tenant TCE. En el primer contrato Luis está pendiente y Eva rechazada.
        await ComprobarAsync(otro.Id);
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: true)).Should().Be("Confirmada");
        await ComprobarAsync(otro.Id, _contrato);

        await using (var tec = Contexto(_tec.Id, _adminTec))
        {
            var luis = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == _luis);
            luis.Retirar(_adminTec, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }
        await ComprobarAsync(otro.Id);

        var nueva = AsignacionTrabajadorContratoAcceso.Asignar(
            _tce.Id, _contrato, centro, _trabajadorLuis, _adminTec, DateTime.UtcNow);
        await using (var tec = Contexto(_tec.Id, _adminTec))
        {
            tec.AsignacionesTrabajadorContratoAcceso.Add(nueva);
            await tec.SaveChangesAsync();
        }
        await ComprobarAsync(otro.Id);
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, nueva.Id, confirmar: true)).Should().Be("Confirmada");
        await ComprobarAsync(otro.Id, _contrato);

        async Task ComprobarAsync(params Guid[] contratosDeLuis)
        {
            await using var contexto = Contexto(_tce.Id, _gestorTce);
            var usuario = new CurrentUserServiceFalso(_gestorTce, Roles.GestorCae, tenantOrigenId: _tce.Id);
            var alcance = new AlcanceDatosServiceFalso();
            var puerta = new PuertaQuePermite();
            using var servicios = new ServiceCollection()
                .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaInboundVigenteQueryHandler(
                    contexto, new TenantActualAmbiental { TenantId = _tce.Id }, TimeProvider.System))
                .BuildServiceProvider();
            var mediador = new Mediator(servicios);
            var informe = await new ObtenerInformeCumplimientoInboundQueryHandler(
                contexto, contexto, contexto, contexto, contexto, contexto, alcance, puerta, usuario, mediador,
                new CaeManager.Application.Common.InvalidadorAlcanceInerte())
                .Handle(new ObtenerInformeCumplimientoInboundQuery(), CancellationToken.None)
                ?? throw new InvalidOperationException("Con línea Inbound vigente se esperaba un informe.");
            informe.Total.Should().Be(new RecuentoCumplimientoInbound(0, 0, 0, contratosDeLuis.Length));
            informe.Centros.Single().EmpresasContratistas.Single().TrabajadoresConfirmados.Should().Be(1);

            var reclamacion = await new ObtenerReclamacionRequisitosInboundQueryHandler(
                contexto, contexto, contexto, contexto, contexto, contexto, contexto, alcance, puerta, usuario, mediador,
                new CaeManager.Application.Common.InvalidadorAlcanceInerte())
                .Handle(new ObtenerReclamacionRequisitosInboundQuery(), CancellationToken.None)
                ?? throw new InvalidOperationException("Con línea Inbound vigente se esperaba una reclamación.");
            var pendientes = reclamacion.EmpresasContratistas.Single().Pendientes;
            pendientes.Should().OnlyContain(p => p.TrabajadorOrigenId == _trabajadorLuis);
            pendientes.Select(p => p.ContratoAccesoId).Should().BeEquivalentTo(contratosDeLuis);
            var asistencia = new ObtenerPreviaAportacionAsistidaQueryHandler(
                contexto, contexto, contexto, contexto, contexto, contexto, alcance, puerta, mediador,
                new CaeManager.Application.Common.InvalidadorAlcanceInerte(), usuario,
                new ActorFijo(ActorAuditoria.Normal(_gestorTce)), TimeProvider.System);
            var consulta = new ObtenerPreviaAportacionAsistidaQuery(
                _contrato, _contratistaEnTce, pendientes.First().TipoDocumentoId, _trabajadorLuis);
            (await asistencia.Handle(consulta, default) is not null).Should().Be(contratosDeLuis.Contains(_contrato));
            (await asistencia.Handle(consulta with { TrabajadorOrigenId = ana }, default)).Should().BeNull();
        }
    }

    private async Task SembrarEvidenciasRechazadasAsync(Guid centro, Guid ana, Guid otroContrato)
    {
        await using var contexto = Contexto(_tce.Id);
        var tipo = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();
        var plantilla = PlantillaRequisitos.ParaCentro(centro);
        plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        contexto.PlantillasRequisitos.Add(plantilla);
        Rechazar(_contrato, ana, "Ana", "12345678Z");
        Rechazar(_contrato, _trabajadorEva, "Eva", "00000001R");
        Rechazar(_contrato, _trabajadorLuis, "Luis", "00000000T");
        Rechazar(otroContrato, _trabajadorLuis, "Luis", "00000000T");
        await contexto.SaveChangesAsync();

        void Rechazar(Guid contrato, Guid trabajador, string nombre, string documento)
        {
            var evidencia = EvidenciaInbound.Registrar(
                new EvidenciaInbound.Procedencia(contrato, _tec.Id, Guid.NewGuid(), Guid.NewGuid()),
                tipo.Id, new EvidenciaInbound.Sujeto(trabajador, nombre, documento), _hoy.AddDays(-2), _hoy.AddMonths(1),
                false, null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
                _gestorTce, DateTime.UtcNow);
            evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Escaneo ilegible", _gestorTce, DateTime.UtcNow);
            contexto.EvidenciasInbound.Add(evidencia);
        }
    }

    [Fact]
    public async Task Una_asignacion_retirada_no_se_decide()
    {
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            var eva = await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == _eva);
            eva.Retirar(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _eva, confirmar: true)).Should().Be("Retirada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _eva, confirmar: false)).Should().Be("Retirada");
        (await EstadoAsync(_eva)).Estado.Should().Be("PendienteDeConfirmar");
    }

    [Fact]
    public async Task Otro_Tenant_TCE_no_decide_y_un_contrato_no_sirve_para_decidir_la_asignacion_de_otro()
    {
        (await DecidirAsync(_otroTce.Id, _adminOtroTce, _contrato, _ana, confirmar: true)).Should().Be("NoEncontrada");
        (await DecidirAsync(_otroTce.Id, _adminOtroTce, _deOtroTce, _ana, confirmar: true)).Should().Be("NoEncontrada",
            "la asignación tiene que ser del contrato que se nombra");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _anaEnOtroTce, confirmar: true)).Should().Be("NoEncontrada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, Guid.NewGuid(), confirmar: true)).Should().Be("NoEncontrada");
        (await EstadoAsync(_ana)).Estado.Should().Be("PendienteDeConfirmar");
        (await EstadoAsync(_anaEnOtroTce)).Estado.Should().Be("PendienteDeConfirmar");

        (await DecidirAsync(_otroTce.Id, _adminOtroTce, _deOtroTce, _anaEnOtroTce, confirmar: true)).Should().Be("Confirmada",
            "control positivo: OTRO_TCE sí decide la de su contrato");
        await LeeAsync([_deEmpresa]);
    }

    [Fact]
    public async Task El_Tenant_TEC_no_se_confirma_ni_por_la_funcion_ni_por_UPDATE_directo()
    {
        (await DecidirAsync(_tec.Id, _adminTec, _contrato, _ana, confirmar: true)).Should().Be("NoEncontrada",
            "el contrato no es del Tenant del contexto");

        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            var directo = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(
                    """UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "Estado" = 'Confirmada', "DecididaEnUtc" = now() WHERE "Id" = {0}""",
                    _ana))
                .Should().ThrowAsync<PostgresException>();
            directo.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        }

        (await EstadoAsync(_ana)).Estado.Should().Be("PendienteDeConfirmar");
        await LeeAsync([_deEmpresa]);
    }

    [Fact]
    public async Task Confirmar_la_asignacion_de_un_Trabajador_anonimizado_o_eliminado_responde_NoEncontrada_y_rechazarla_no_cambia()
    {
        await using (var contexto = Contexto(_tec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajadorLuis)).Anonimizar(DateTime.UtcNow);
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajadorEva)).MarcarComoEliminado(_adminTec);
            await contexto.SaveChangesAsync();
        }

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("Confirmada",
            "control positivo: la asignación de un Trabajador vivo del mismo contrato sí se confirma");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: true)).Should().Be("NoEncontrada",
            "un Trabajador anonimizado responde como una asignación que no existe");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _eva, confirmar: true, superarCupo: true)).Should().Be("NoEncontrada",
            "un Trabajador eliminado tampoco se confirma, ni con la confirmación explícita del cupo");
        (await EstadoAsync(_luis)).Estado.Should().Be("PendienteDeConfirmar");
        (await EstadoAsync(_eva)).Estado.Should().Be("PendienteDeConfirmar");

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: false)).Should().Be("Rechazada", "rechazar no cambia");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _eva, confirmar: false)).Should().Be("Rechazada");
        (await EstadoAsync(_luis)).Estado.Should().Be("Rechazada");
    }

    [Fact]
    public async Task Confirmar_bloquea_al_Trabajador_frente_a_una_anonimizacion_a_la_vez_en_los_dos_ordenes()
    {
        // Primero la decisión: confirma a Luis y no termina; la anonimización de Luis en el Tenant TEC espera a su COMMIT.
        await using (var decision = Contexto(_tce.Id, _gestorTce))
        await using (var transaccion = await decision.Database.BeginTransactionAsync())
        {
            (await new DecisorAsignacionTrabajadorTceEnBase(decision).DecidirAsync(_contrato, _luis, confirmar: true))
                .Should().Be(RespuestaDecisionAsignacion.Confirmada);
            var pid = ((NpgsqlConnection)decision.Database.GetDbConnection()).ProcessID;

            var anonimizacion = AnonimizarAsync(_trabajadorLuis);
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, anonimizacion,
                "la anonimización espera el FOR SHARE que la confirmación tomó sobre el Trabajador");
            await transaccion.CommitAsync();
            await anonimizacion;
        }

        (await EstadoAsync(_luis)).Estado.Should().Be("Confirmada", "la anonimización llegó después de la decisión");

        // Después al revés: la anonimización de Eva está a medias y la confirmación espera; al terminar, Eva ya no se confirma.
        await using (var anonimizacion = new NpgsqlConnection(_cadena))
        {
            await anonimizacion.OpenAsync();
            await using var transaccion = await anonimizacion.BeginTransactionAsync();
            await using (var marcar = new NpgsqlCommand(
                             """UPDATE public."Trabajadores" SET "AnonimizadoEnUtc" = now() WHERE "Id" = @id""", anonimizacion, transaccion))
            {
                marcar.Parameters.AddWithValue("id", _trabajadorEva);
                (await marcar.ExecuteNonQueryAsync()).Should().Be(1);
            }

            var confirmacion = DecidirAsync(_tce.Id, _gestorTce, _contrato, _eva, confirmar: true);
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, anonimizacion.ProcessID, confirmacion,
                "la confirmación espera a la anonimización en curso antes de mirar al Trabajador");
            await transaccion.CommitAsync();
            (await confirmacion).Should().Be("NoEncontrada", "al confirmarse la anonimización, la fila ya no cumple la condición");
        }

        (await EstadoAsync(_eva)).Estado.Should().Be("PendienteDeConfirmar");
    }

    private async Task AnonimizarAsync(Guid trabajador)
    {
        await Task.Yield();
        await using var contexto = Contexto(_tec.Id);
        (await contexto.Trabajadores.SingleAsync(t => t.Id == trabajador)).Anonimizar(DateTime.UtcNow);
        await contexto.SaveChangesAsync();
    }

    [Fact]
    public async Task Sin_consumidor_el_runtime_no_ejecuta_el_cupo_ni_con_contexto_firmado_y_con_EXECUTE_si()
    {
        // Sin EXECUTE desde EndureceFuncionesDefinerInbound: el mismo contexto firmado que lee abajo recibe 42501.
        var excepcion = await Assert.ThrowsAsync<PostgresException>(() => CupoTecAsync(_tec.Id, _adminTec, _contrato, conceder: false));
        excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        excepcion.MessageText.Should().NotContain("Sin contexto firmado", "lo niega el privilegio, no la comprobación del contexto");

        (await CupoTecAsync(_tec.Id, _adminTec, _contrato)).Should().Be(new CupoLeido(null, 0),
            "control: con EXECUTE concedido en esta base, la misma llamada lee");
    }

    [Fact]
    public async Task Sin_contexto_firmado_las_dos_funciones_responden_42501()
    {
        await FuncionesInboundSinConsumidorDePrueba.ConcederAlRuntimeAsync(_cadena, FuncionesInboundSinConsumidorDePrueba.CupoContrato);
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        foreach (var sql in new[]
                 {
                     $"SELECT public.app_inbound_tce_decidir_asignacion('{_contrato}', '{_ana}', true, false)",
                     $"SELECT * FROM public.app_inbound_tec_cupo_contrato('{_contrato}')",
                 })
        {
            await using var comando = new NpgsqlCommand(sql, conexion);
            (await FluentActions.Awaiting(() => comando.ExecuteScalarAsync()).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        }
    }

    [Fact]
    public async Task El_limite_impide_confirmar_aunque_se_pida_superarlo_y_el_Tenant_TEC_lo_lee()
    {
        (await CupoTecAsync(_tec.Id, _adminTec, _contrato)).Should().Be(new CupoLeido(null, 0), "sin cupo es sin límite");
        await FijarCupoAsync(_contrato, 1);
        (await CupoTecAsync(_tec.Id, _adminTec, _contrato)).Should().Be(new CupoLeido(1, 0));

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("Confirmada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: true)).Should().Be("SuperaCupo");
        (await EstadoAsync(_luis)).Estado.Should().Be("PendienteDeConfirmar", "con el límite lleno no se escribe");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: false)).Should().Be("Rechazada",
            "rechazar no mira el cupo");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _eva, confirmar: true, superarCupo: true)).Should().Be("SuperaCupo",
            "la función ya no admite superarlo, ni aunque lo pida la ranura anterior");
        (await EstadoAsync(_eva)).Estado.Should().Be("PendienteDeConfirmar");
        (await CupoTecAsync(_tec.Id, _adminTec, _contrato)).Should().Be(new CupoLeido(1, 1));

        (await CupoTecAsync(_otroTce.Id, _adminOtroTce, _contrato)).Should().BeNull("el cupo solo lo lee el Tenant TEC vinculado");
        (await CupoTecAsync(_tce.Id, _gestorTce, _contrato)).Should().BeNull("el propio Tenant TCE no es el Tenant TEC del contrato");
    }

    [Fact]
    public async Task La_actividad_del_Tenant_TCE_sigue_el_cupo_al_confirmar_y_excluye_las_bajas()
    {
        await FijarCupoAsync(_contrato, 1);
        (await ActividadAsync()).Should().Contain(_contrato, 0);
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: true)).Should().Be("Confirmada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("SuperaCupo");
        (await ActividadAsync()).Should().Contain(_contrato, 1);

        await AnonimizarAsync(_trabajadorLuis);
        (await ActividadAsync()).Should().Contain(_contrato, 0);
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("Confirmada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _eva, confirmar: true)).Should().Be("SuperaCupo");
        await FijarCupoAsync(_contrato, 2);
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _eva, confirmar: true)).Should().Be("Confirmada");
        (await ActividadAsync()).Should().Contain(_contrato, 2);

        await using (var contexto = Contexto(_tec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajadorEva)).MarcarComoEliminado(_adminTec);
            await contexto.SaveChangesAsync();
        }
        (await ActividadAsync()).Should().Contain(_contrato, 1);
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == _ana)).Retirar(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }
        (await ActividadAsync()).Should().Contain(_contrato, 0);
    }

    [Fact]
    public async Task La_actividad_omite_el_contrato_de_otro_Tenant_TCE_y_el_propio_fuera_de_cartera()
    {
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("Confirmada");
        (await DecidirAsync(_otroTce.Id, _adminOtroTce, _deOtroTce, _anaEnOtroTce, confirmar: true)).Should().Be("Confirmada");

        (await ActividadAsync()).Should().BeEquivalentTo(new Dictionary<Guid, int> { [_contrato] = 1 });
        (await ActividadAsync(new AlcanceDatosServiceFalso(clienteIds: []))).Should().BeEmpty();
    }

    [Fact]
    public async Task Vuelta05_El_alta_futura_no_libera_la_plaza_confirmada()
    {
        await FijarCupoAsync(_contrato, 1);
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: true)).Should().Be("Confirmada");
        (await ActividadAsync()).Should().Contain(_contrato, 1);

        await using (var tec = Contexto(_tec.Id, _adminTec))
        {
            var luis = await tec.Trabajadores.SingleAsync(t => t.Id == _trabajadorLuis);
            luis.ActualizarFicha(null, null, null, null, null, _hoy.AddDays(2), null, null, null, null, null);
            await tec.SaveChangesAsync();
        }

        (await ActividadAsync()).Should().Contain(_contrato, 1);
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("SuperaCupo");
    }

    private async Task<IReadOnlyDictionary<Guid, int>> ActividadAsync(IAlcanceDatosService? cartera = null)
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddMediatR(c => c.RegisterServicesFromAssemblyContaining<LineaInboundVigenteQuery>());
        servicios.AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(
            new LineaInboundVigenteQueryHandler(contexto, tenant, TimeProvider.System));
        await using var proveedor = servicios.BuildServiceProvider();
        var handler = new ObtenerActividadContratosAccesoQueryHandler(contexto, cartera ?? new AlcanceDatosServiceFalso(),
            new PuertaQuePermite(), tenant, proveedor.GetRequiredService<ISender>());
        return await handler.Handle(new ObtenerActividadContratosAccesoQuery([_contrato, _deOtroTce]), CancellationToken.None);
    }

    [Fact]
    public async Task Al_confirmar_solo_tiene_su_limite_la_subcontratista_que_figura_en_el_contrato()
    {
        await FijarCupoAsync(_contrato, 1);
        Guid deSub;
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            var sub = Empresa.CrearComoContraparte("Subcontratista", "B10380202");
            contexto.Empresas.Add(sub);
            await contexto.SaveChangesAsync();
            var pol = Trabajador.DeEmpresa(sub.Id, "Pol", "Mas", "00000005M");
            contexto.Trabajadores.Add(pol);
            await contexto.SaveChangesAsync();
            var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, _contrato, await CentroDelContratoAsync(_contrato), pol.Id, _adminTec, DateTime.UtcNow);
            contexto.AsignacionesTrabajadorContratoAcceso.Add(asignacion);
            await contexto.SaveChangesAsync();
            deSub = asignacion.Id;
        }

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: true)).Should().Be("Confirmada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, deSub, confirmar: true)).Should().Be("SuperaCupo");

        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            var enTce = Empresa.CrearComoContraparte("Subcontratista", "B10380202");
            contexto.Empresas.Add(enTce);
            await contexto.SaveChangesAsync();
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato);
            contrato.AnadirParticipacion(enTce.Id, _hoy, participacionPadreId: contrato.Participaciones.Single().Id);
            await contexto.SaveChangesAsync();
        }

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, deSub, confirmar: true)).Should().Be("Confirmada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("SuperaCupo", "la Empresa contratista sigue llena");
    }

    [Fact]
    public async Task Al_confirmar_cada_subcontratista_tiene_su_propio_limite()
    {
        await FijarCupoAsync(_contrato, 5, porSubcontratista: 1);
        Guid[] deSub;
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            var sub = Empresa.CrearComoContraparte("Subcontratista", "B10380202");
            contexto.Empresas.Add(sub);
            await contexto.SaveChangesAsync();
            Trabajador[] suyos = [Trabajador.DeEmpresa(sub.Id, "Pol", "Mas", "00000005M"), Trabajador.DeEmpresa(sub.Id, "Eva", "Sanz", "00000003A")];
            contexto.Trabajadores.AddRange(suyos);
            await contexto.SaveChangesAsync();
            var centro = await CentroDelContratoAsync(_contrato);
            var asignaciones = suyos.Select(t => AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, _contrato, centro, t.Id, _adminTec, DateTime.UtcNow)).ToList();
            contexto.AsignacionesTrabajadorContratoAcceso.AddRange(asignaciones);
            await contexto.SaveChangesAsync();
            deSub = [.. asignaciones.Select(a => a.Id)];
        }
        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            var enTce = Empresa.CrearComoContraparte("Subcontratista", "B10380202");
            contexto.Empresas.Add(enTce);
            await contexto.SaveChangesAsync();
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato);
            contrato.AnadirParticipacion(enTce.Id, _hoy, participacionPadreId: contrato.Participaciones.Single().Id);
            await contexto.SaveChangesAsync();
        }

        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, deSub[0], confirmar: true)).Should().Be("Confirmada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, deSub[1], confirmar: true)).Should().Be("SuperaCupo");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _luis, confirmar: true)).Should().Be("Confirmada", "la Empresa contratista tiene plazas");
    }

    [Fact]
    public async Task Dos_confirmaciones_a_la_vez_no_superan_el_limite()
    {
        await FijarCupoAsync(_contrato, 1);

        await using var primera = Contexto(_tce.Id, _gestorTce);
        await using var transaccion = await primera.Database.BeginTransactionAsync();
        (await new DecisorAsignacionTrabajadorTceEnBase(primera).DecidirAsync(_contrato, _ana, confirmar: true))
            .Should().Be(RespuestaDecisionAsignacion.Confirmada);

        var pid = ((NpgsqlConnection)primera.Database.GetDbConnection()).ProcessID;
        var segunda = Task.Run(async () =>
        {
            await using var contexto = Contexto(_tce.Id, _gestorTce);
            await using var suya = await contexto.Database.BeginTransactionAsync();
            var respuesta = await new DecisorAsignacionTrabajadorTceEnBase(contexto).DecidirAsync(_contrato, _luis, confirmar: true);
            await suya.CommitAsync();
            return respuesta;
        });
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, segunda,
            "la segunda espera el bloqueo del contrato que tiene la primera");

        await transaccion.CommitAsync();
        (await segunda).Should().Be(RespuestaDecisionAsignacion.SuperaCupo, "cuenta la confirmación de la primera");
        (await EstadoAsync(_luis)).Estado.Should().Be("PendienteDeConfirmar");
        (await CupoTecAsync(_tec.Id, _adminTec, _contrato)).Should().Be(new CupoLeido(1, 1));
    }

    /// <summary>
    /// «Sin fila de auditoría no hay decisión», con el handler real bajo el runtime: la auditoría falla después de que la
    /// función ya confirmó dentro de la transacción, y la asignación vuelve a quedar sin confirmar. Sin el fallo, la
    /// transición deja exactamente una fila en el Tenant TCE, con su Gestor CAE como Actor real, y ninguna en el Tenant TEC.
    /// </summary>
    [Fact]
    public async Task El_handler_audita_en_el_Tenant_TCE_y_si_la_auditoria_falla_la_asignacion_no_cambia()
    {
        var confirmar = new DecidirAsignacionTrabajadorCommand(_contrato, _ana, DecisionAsignacionTrabajador.Confirmar, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);

        await FluentActions.Awaiting(() => HandlerAsync(h => h.Handle(confirmar, default), auditoriaQueFalla: true))
            .Should().ThrowAsync<InvalidOperationException>();
        var (estado, decidida) = await EstadoAsync(_ana);
        estado.Should().Be("PendienteDeConfirmar", "sin fila de auditoría la confirmación se deshace");
        decidida.Should().BeNull();
        (await AuditoriasAsync(_tce.Id)).Should().Be(0);
        await LeeAsync([_deEmpresa]);

        (await HandlerAsync(h => h.Handle(confirmar, default))).Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Confirmada);
        (await EstadoAsync(_ana)).Estado.Should().Be("Confirmada");
        (await AuditoriasAsync(_tce.Id)).Should().Be(1);
        (await AuditoriasAsync(_tce.Id, _ana, RegistroAuditoria.AccionAsignacionConfirmada)).Should().Be(1,
            "la fila es de la asignación, con la acción y el Gestor CAE como Actor real");
        (await AuditoriasAsync(_tec.Id)).Should().Be(0, "la fila del Tenant TEC no guarda quién decidió (P-4) ni recibe auditoría");
        await LeeAsync([_deEmpresa, _deAna]);

        (await HandlerAsync(h => h.Handle(confirmar, default))).Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.SinCambios);
        (await AuditoriasAsync(_tce.Id)).Should().Be(1, "una decisión repetida no audita");
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_no_se_confirma_pero_si_se_rechaza()
    {
        await EjecutarComoPropietarioAsync(
            """UPDATE public."Centros" SET "EstaEliminado" = true, "EliminadoEnUtc" = now() WHERE "Id" = (SELECT "CentroId" FROM public."ContratosAcceso" WHERE "Id" = @id)""",
            _contrato);

        var confirmar = new DecidirAsignacionTrabajadorCommand(
            _contrato, _ana, DecisionAsignacionTrabajador.Confirmar, await EstadoVistoAsync());
        (await HandlerAsync(h => h.Handle(confirmar, default)))
            .Error.Should().Be(DecisionAsignacionTrabajadorErrores.CentroDeBaja);
        (await EstadoAsync(_ana)).Estado.Should().Be("PendienteDeConfirmar");
        (await AuditoriasAsync(_tce.Id)).Should().Be(0);

        var rechazar = new DecidirAsignacionTrabajadorCommand(
            _contrato, _ana, DecisionAsignacionTrabajador.Rechazar, await EstadoVistoAsync());
        (await HandlerAsync(h => h.Handle(rechazar, default)))
            .Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Rechazada);

        async Task<EstadoAsignacionTrabajadorContrato> EstadoVistoAsync()
        {
            await using var contexto = Contexto(_tce.Id, _gestorTce);
            var consulta = new ObtenerAsignacionesContratoAccesoQueryHandler(
                contexto, new AlcanceDatosServiceFalso(), new PuertaQuePermite(), new LectorAsignacionesContratoTceEnBase(contexto));
            var filas = await consulta.Handle(new ObtenerAsignacionesContratoAccesoQuery(_contrato), CancellationToken.None);
            filas.Should().NotBeNull();
            return filas!.Single(f => f.AsignacionId == _ana).Estado;
        }
    }

    [Fact]
    public async Task Sin_la_linea_Inbound_vigente_del_Tenant_TCE_la_base_niega_sin_cambiar_ni_auditar()
    {
        await EjecutarComoPropietarioAsync(
            """UPDATE public."ProductosContratados" SET "Estado" = 'Finalizado', "VigenteHastaUtc" = now() WHERE "TenantId" = @id""", _tce.Id);

        (await ActividadAsync()).Should().BeEmpty("sin línea vigente la lectura de confirmadas no acredita un cero");
        (await FluentActions.Awaiting(() => DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true))
            .Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await HandlerAsync(h => h.Handle(new DecidirAsignacionTrabajadorCommand(_contrato, _ana, DecisionAsignacionTrabajador.Confirmar,
            EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar), default)))
            .Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo, "la base es la segunda barrera aunque la aplicación deje pasar");
        (await EstadoAsync(_ana)).Estado.Should().Be("PendienteDeConfirmar");
        (await AuditoriasAsync(_tce.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Una_asignacion_de_un_Centro_anterior_o_de_un_contrato_sin_vincular_no_se_decide()
    {
        Guid nuevoCentro;
        await using (var contexto = Contexto(_tce.Id))
        {
            var centro = new Centro(_propiaTce, _propiaTce, "Centro nuevo del contrato");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(_propiaTce, centro.Id, _contratistaEnTce, _hoy.AddDays(-1), null, null);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
            nuevoCentro = centro.Id;

            await using var contextoTec = Contexto(_tec.Id, _adminTec);
            var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, contrato.Id, centro.Id, _trabajadorLuis, _adminTec, DateTime.UtcNow);
            contextoTec.AsignacionesTrabajadorContratoAcceso.Add(asignacion);
            await contextoTec.SaveChangesAsync();

            // La misma asignación del mismo Centro se puede confirmar en cuanto se vincula el contrato con el Tenant TEC.
            (await DecidirAsync(_tce.Id, _gestorTce, contrato.Id, asignacion.Id, confirmar: true)).Should().Be("NoEncontrada");
            (await DecidirAsync(_tce.Id, _gestorTce, contrato.Id, asignacion.Id, confirmar: false)).Should().Be("NoEncontrada");
            (await EstadoAsync(asignacion.Id)).Estado.Should().Be("PendienteDeConfirmar");
            contrato.VincularTenantContratista(_tec.Id);
            await contexto.SaveChangesAsync();
            (await DecidirAsync(_tce.Id, _gestorTce, contrato.Id, asignacion.Id, confirmar: true)).Should().Be("Confirmada");
        }

        // El contrato cambia de Centro: la asignación de Ana nombra el anterior, ya no daría lectura (C4) y tampoco se decide.
        await EjecutarComoPropietarioAsync(
            """UPDATE public."ContratosAcceso" SET "CentroId" = @centro WHERE "Id" = @id""", _contrato, ("centro", nuevoCentro));
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("NoEncontrada");
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: false)).Should().Be("NoEncontrada");
        (await EstadoAsync(_ana)).Estado.Should().Be("PendienteDeConfirmar");
    }

    /// <summary>
    /// Quien rechaza tenía la asignación en pantalla pendiente y otra sesión la confirmó antes: el handler real deshace con
    /// <c>RollbackAsync</c> lo que la función ya había escrito. Con el estado actual a la vista, el rechazo sí se guarda.
    /// </summary>
    [Fact]
    public async Task Un_rechazo_sobre_un_estado_que_ya_no_es_el_actual_se_deshace_sin_auditar()
    {
        (await DecidirAsync(_tce.Id, _gestorTce, _contrato, _ana, confirmar: true)).Should().Be("Confirmada");
        var (_, confirmadaEn) = await EstadoAsync(_ana);
        var rechazar = new DecidirAsignacionTrabajadorCommand(_contrato, _ana, DecisionAsignacionTrabajador.Rechazar,
            EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);

        (await HandlerAsync(h => h.Handle(rechazar, default))).Error.Should().Be(DecisionAsignacionTrabajadorErrores.EstadoCambiado);

        var (estado, decidida) = await EstadoAsync(_ana);
        estado.Should().Be("Confirmada");
        decidida.Should().Be(confirmadaEn);
        (await AuditoriasAsync(_tce.Id)).Should().Be(0);
        await LeeAsync([_deEmpresa, _deAna]);

        var conElEstadoActual = rechazar with { EstadoVisto = EstadoAsignacionTrabajadorContrato.Confirmada };
        (await HandlerAsync(h => h.Handle(conElEstadoActual, default))).Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Rechazada);
        (await AuditoriasAsync(_tce.Id, _ana, RegistroAuditoria.AccionAsignacionRechazada)).Should().Be(1);
        await LeeAsync([_deEmpresa]);
    }

    [Fact]
    public async Task Con_la_respuesta_del_COMMIT_perdida_la_decision_se_devuelve_como_hecha_y_se_audita_una_vez()
    {
        var confirmar = new DecidirAsignacionTrabajadorCommand(_contrato, _ana, DecisionAsignacionTrabajador.Confirmar,
            EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        var fallo = new PerderRespuestaDelCommit();

        var resultado = await HandlerAsync(h => h.Handle(confirmar, default), interceptor: fallo);

        fallo.Provocado.Should().BeTrue();
        resultado.Valor.Should().Be(ResultadoDecisionAsignacionTrabajador.Confirmada);
        (await EstadoAsync(_ana)).Estado.Should().Be("Confirmada");
        (await AuditoriasAsync(_tce.Id, _ana, RegistroAuditoria.AccionAsignacionConfirmada)).Should().Be(1);
    }

    /// <summary>La primera transacción se confirma y el cliente no recibe la respuesta.</summary>
    private sealed class PerderRespuestaDelCommit : DbTransactionInterceptor
    {
        public bool Provocado { get; private set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Provocado) return Task.CompletedTask;
            Provocado = true;
            throw new TimeoutException("Se perdió la respuesta del COMMIT.");
        }
    }

    /// <summary>
    /// El handler real sobre el contexto del Gestor CAE del Tenant TCE. La capacidad, la Sesión Privilegiada, la
    /// impersonación y la cartera las prueban <c>DecidirAsignacionTrabajadorCommandTests</c>; aquí se dejan pasar para medir
    /// la base y la transacción con la auditoría real.
    /// </summary>
    private async Task<TResultado> HandlerAsync<TResultado>(
        Func<DecidirAsignacionTrabajadorCommandHandler, Task<TResultado>> accion, bool auditoriaQueFalla = false,
        CarteraQueSeRetiraAlDecidir? cartera = null, IInterceptor? interceptor = null)
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce, interceptor);
        IRegistroAccesoDatoSensibleRepository auditoria = auditoriaQueFalla
            ? new AuditoriaQueFalla()
            : new RegistroAccesoDatoSensibleRepository(contexto, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance);
        IDecisorAsignacionTrabajadorTce decisor = new DecisorAsignacionTrabajadorTceEnBase(contexto);
        if (cartera is not null)
            decisor = new DecisorQueRetiraLaCartera(decisor, cartera);
        var handler = new DecidirAsignacionTrabajadorCommandHandler(
            new PuertaQuePermite(), (IAlcanceDatosService?)cartera ?? new AlcanceDatosServiceFalso(), new SinSesionPrivilegiada(),
            new ActorFijo(ActorAuditoria.Normal(_gestorTce)), new ContratoAccesoRepository(contexto), contexto, decisor, auditoria,
            new TransaccionDeComando(contexto), new InvalidadorAlcanceInerte());
        return await accion(handler);
    }

    /// <summary>
    /// La Asignación de Cartera se retira mientras la función espera los bloqueos, con el handler real bajo el runtime: la
    /// función ya confirmó dentro de la transacción, la recomprobación de la cartera falla y la transacción se deshace con
    /// <c>RollbackAsync</c> (no por excepción, como en el caso de la auditoría). La asignación sigue sin confirmar, sin
    /// auditoría y sin lectura para el Tenant TCE.
    /// </summary>
    [Fact]
    public async Task Si_la_cartera_se_retira_mientras_la_funcion_decide_la_confirmacion_se_deshace_sin_auditar()
    {
        var confirmar = new DecidirAsignacionTrabajadorCommand(_contrato, _ana, DecisionAsignacionTrabajador.Confirmar, EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar);
        var cartera = new CarteraQueSeRetiraAlDecidir();

        var resultado = await HandlerAsync(h => h.Handle(confirmar, default), cartera: cartera);

        resultado.Error.Should().Be(DecisionAsignacionTrabajadorErrores.NoEncontrada);
        cartera.Retirada.Should().BeTrue("la función llegó a ejecutarse antes de la recomprobación");
        var (estado, decidida) = await EstadoAsync(_ana);
        estado.Should().Be("PendienteDeConfirmar", "la confirmación de la función se deshace con la transacción");
        decidida.Should().BeNull();
        (await AuditoriasAsync(_tce.Id)).Should().Be(0);
        await LeeAsync([_deEmpresa]);
    }

    /// <summary>Cartera con todo visible hasta que la función decide; después, vacía (la del Gestor CAE retirada).</summary>
    private sealed class CarteraQueSeRetiraAlDecidir : IAlcanceDatosService
    {
        private readonly AlcanceDatosServiceFalso _antes = new();
        private readonly AlcanceDatosServiceFalso _despues = new(clienteIds: [], centroIds: [], empresaIds: [], subcontrataIds: [],
            trabajadorIds: [], vehiculoIds: [], empresaIdsParaGestion: [], subcontrataIdsParaGestion: [], centroIdsParaGestion: []);

        public bool Retirada { get; private set; }

        public void Retirar() => Retirada = true;

        private IAlcanceDatosService Actual => Retirada ? _despues : _antes;

        public Task<bool> TieneAccesoTotalAsync(CancellationToken cancellationToken = default) => Actual.TieneAccesoTotalAsync(cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerClienteIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerClienteIdsVisiblesAsync(cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(
            EquipoBloqueado equipo, CancellationToken cancellationToken = default) =>
            Actual.ObtenerClientesEmpresarialesConEquipoBloqueadoAsync(equipo, cancellationToken);
        public Task<bool> OperaDesdeElLadoDeGestionAsync(CancellationToken cancellationToken = default) => Actual.OperaDesdeElLadoDeGestionAsync(cancellationToken);

        public Task<IReadOnlyCollection<Guid>> ObtenerDocumentoIdsHechosParaOtroClienteAsync(CancellationToken cancellationToken = default) =>
            Actual.ObtenerDocumentoIdsHechosParaOtroClienteAsync(cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerCentroIdsParaGestionAsync(CancellationToken cancellationToken = default) => Actual.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerEmpresaIdsVisiblesAsync(cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerEmpresaIdsParaGestionAsync(CancellationToken cancellationToken = default) => Actual.ObtenerEmpresaIdsParaGestionAsync(cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerSubcontrataIdsVisiblesAsync(cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerSubcontrataIdsParaGestionAsync(CancellationToken cancellationToken = default) => Actual.ObtenerSubcontrataIdsParaGestionAsync(cancellationToken);
        public Task<bool> SubcontrataEliminadaParaGestionVisibleAsync(Guid subcontrataId, CancellationToken cancellationToken = default) => Actual.SubcontrataEliminadaParaGestionVisibleAsync(subcontrataId, cancellationToken);
        public Task<bool> VehiculoEliminadoVisibleAsync(Guid? empresaId, Guid? empresaSubcontratistaId, CancellationToken cancellationToken = default) => Actual.VehiculoEliminadoVisibleAsync(empresaId, empresaSubcontratistaId, cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerTrabajadorIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerTrabajadorIdsVisiblesAsync(cancellationToken);
        public Task<IReadOnlyList<Guid>?> ObtenerVehiculoIdsVisiblesAsync(CancellationToken cancellationToken = default) => Actual.ObtenerVehiculoIdsVisiblesAsync(cancellationToken);
        public Task<bool> ConexionIntegracionVisibleAsync(Guid conexionIntegracionId, CancellationToken cancellationToken = default) => Actual.ConexionIntegracionVisibleAsync(conexionIntegracionId, cancellationToken);
    }

    /// <summary>La función real y una pérdida simulada de visibilidad tras la espera, por ejemplo por vencimiento.</summary>
    private sealed class DecisorQueRetiraLaCartera(IDecisorAsignacionTrabajadorTce real, CarteraQueSeRetiraAlDecidir cartera)
        : IDecisorAsignacionTrabajadorTce
    {
        public Task<IReadOnlySet<Guid>> BloquearCarteraAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            real.BloquearCarteraAsync(usuarioId, cancellationToken);

        public async Task<RespuestaDecisionAsignacion> DecidirAsync(
            Guid contratoAccesoId, Guid asignacionId, bool confirmar, CancellationToken cancellationToken = default)
        {
            var respuesta = await real.DecidirAsync(contratoAccesoId, asignacionId, confirmar, cancellationToken);
            respuesta.Should().Be(RespuestaDecisionAsignacion.Confirmada, "la función tiene que haber escrito para que el test mida el rollback");
            cartera.Retirar();
            return respuesta;
        }
    }

    /// <summary>Filas de auditoría de decisiones sobre asignaciones en un Tenant; con asignación y acción, solo las de esa
    /// asignación, con esa acción y con el Gestor CAE del Tenant TCE como Actor real.</summary>
    private async Task<int> AuditoriasAsync(Guid tenant, Guid? asignacion = null, string? accion = null)
    {
        await using var contexto = Contexto(tenant);
        var filas = contexto.RegistrosAuditoria.Where(r => r.TenantId == tenant
            && (r.Accion == RegistroAuditoria.AccionAsignacionConfirmada || r.Accion == RegistroAuditoria.AccionAsignacionRechazada));
        if (asignacion is { } id)
            filas = filas.Where(r => r.EntidadId == id && r.Accion == accion && r.ActorRealUsuarioId == _gestorTce);
        return await filas.CountAsync();
    }

    private async Task EjecutarComoPropietarioAsync(string sql, Guid id, (string Nombre, Guid Valor)? otro = null)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        comando.Parameters.AddWithValue("id", id);
        if (otro is { } p)
            comando.Parameters.AddWithValue(p.Nombre, p.Valor);
        (await comando.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private sealed class AuditoriaQueFalla : IRegistroAccesoDatoSensibleRepository
    {
        public Task GuardarAsync(RegistroAuditoria registro, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Auditoría caída (simulada).");
    }

    private sealed class PuertaQuePermite : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class LecturaDeAdjuntoRevocable(IPoliticaNotaInterna politica) : IPoliticaNotaInterna
    {
        public int LecturasRestantes { get; set; } = int.MaxValue;

        public Task<bool> PuedeLeerAsync(CancellationToken cancellationToken = default) =>
            LecturasRestantes-- > 0 ? politica.PuedeLeerAsync(cancellationToken) : Task.FromResult(false);

        public Task<bool> TieneAccesoTotalAlTenantAsync(CancellationToken cancellationToken = default) =>
            politica.TieneAccesoTotalAlTenantAsync(cancellationToken);
    }

    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private async Task<string> DecidirAsync(Guid tenant, Guid usuario, Guid contrato, Guid asignacion, bool confirmar, bool superarCupo = false)
    {
        await using var contexto = Contexto(tenant, usuario);
        return (await contexto.Database.SqlQueryRaw<string>(
            """SELECT public.app_inbound_tce_decidir_asignacion(@contrato, @asignacion, @confirmar, @superar) AS "Value" """,
            new NpgsqlParameter("contrato", contrato),
            new NpgsqlParameter("asignacion", asignacion),
            new NpgsqlParameter("confirmar", confirmar),
            new NpgsqlParameter("superar", superarCupo)).ToListAsync()).Single();
    }

    private sealed class FilaCupo
    {
        public int? CupoTrabajadores { get; set; }
        public int Confirmadas { get; set; }
    }

    private sealed record CupoLeido(int? Cupo, int Confirmadas);

    // El cupo está sin consumidor y sin EXECUTE: sus reglas se fijan con EXECUTE concedido en esta base
    // (FuncionesInboundSinConsumidorDePrueba), salvo en la prueba que fija el 42501.
    private async Task<CupoLeido?> CupoTecAsync(Guid tenant, Guid usuario, Guid contrato, bool conceder = true)
    {
        if (conceder)
            await FuncionesInboundSinConsumidorDePrueba.ConcederAlRuntimeAsync(_cadena, FuncionesInboundSinConsumidorDePrueba.CupoContrato);
        await using var contexto = Contexto(tenant, usuario);
        var filas = await contexto.Database.SqlQueryRaw<FilaCupo>(
            "SELECT * FROM public.app_inbound_tec_cupo_contrato(@contrato)", new NpgsqlParameter("contrato", contrato)).ToListAsync();
        return filas.Count == 0 ? null : new CupoLeido(filas.Single().CupoTrabajadores, filas.Single().Confirmadas);
    }

    // Aquí y no en la preparación común: varias pruebas de esta clase crean su propia plantilla para el mismo Centro.
    private async Task LeeAsync(Guid[] esperados)
    {
        await using (var siembra = Contexto(_tce.Id))
            await PedidosDelCentroDePrueba.PedirAsync(siembra, await CentroDelContratoAsync(_contrato), PedidosDelCentroDePrueba.Formacion, PedidosDelCentroDePrueba.Seguro);
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        (await new LectorDocumentosInboundEnBase(contexto).DocumentosAutorizadosAsync(_contrato)).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo(esperados);
    }

    private async Task<(string Estado, DateTime? DecididaEnUtc)> EstadoAsync(Guid asignacion)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT "Estado", "DecididaEnUtc" FROM public."AsignacionesTrabajadorContratoAcceso" WHERE "Id" = @id""", conexion);
        comando.Parameters.AddWithValue("id", asignacion);
        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        return (lector.GetString(0), lector.IsDBNull(1) ? null : lector.GetDateTime(1));
    }

    private async Task FijarCupoAsync(Guid contrato, int cupo, int? porSubcontratista = null)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            UPDATE public."ContratosAcceso"
               SET "CupoTrabajadores" = @cupo, "CupoTrabajadoresSubcontratista" = @sub, "MotivoCupo" = 'Aforo del centro'
             WHERE "Id" = @id
            """, conexion);
        comando.Parameters.AddWithValue("cupo", cupo);
        comando.Parameters.Add(new NpgsqlParameter("sub", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)porSubcontratista ?? DBNull.Value });
        comando.Parameters.AddWithValue("id", contrato);
        (await comando.ExecuteNonQueryAsync()).Should().Be(1);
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
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, IInterceptor? interceptor = null)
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
        if (interceptor is not null)
            opciones.AddInterceptors(interceptor);
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
