using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.ActualizarDocumentoDesdeAdjunto;
using CaeManager.Application.Comunicaciones.Commands.AsignarAdjuntosLote;
using CaeManager.Application.Comunicaciones.Commands.FijarDestinoAdjunto;
using CaeManager.Application.Comunicaciones.Commands.ResolverAdjunto;
using CaeManager.Application.Comunicaciones.Queries.ObtenerDocumentosARenovarDesdeAdjunto;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRepartoAdjuntos;
using CaeManager.Application.Comunicaciones.Queries;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using TenantActualFijo = CaeManager.Application.Tests.Inbound.AutorizacionesLectura.TenantActualFijo;

namespace CaeManager.Application.Tests.Comunicaciones;

public class RepartoAdjuntosTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ComunicacionesQueryContextFalso _contexto = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly EventoConversacionRepositorioFalso _eventos = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly DocumentosConLecturaRompible _documentos = new();
    private readonly FileStorageServiceFalso _almacen = new();
    private readonly AdjuntoRepositorioFalso _repositorio;
    private readonly Guid _empresaConversacionId = Guid.NewGuid();
    private readonly Conversacion _conversacion;

    public RepartoAdjuntosTests()
    {
        _conversacion = new Conversacion("Documentación", empresaId: _empresaConversacionId);
        _repositorio = new AdjuntoRepositorioFalso(_contexto);
    }

    private AdjuntoMensaje Sembrar(DireccionMensaje direccion = DireccionMensaje.Entrante, Conversacion? conversacion = null, string archivoUrl = "clave")
    {
        conversacion ??= _conversacion;
        if (!_contexto.ListaConversaciones.Contains(conversacion)) _contexto.ListaConversaciones.Add(conversacion);
        var mensaje = new Mensaje(conversacion.Id, direccion, CanalConversacion.Correo, "remitente", "asunto", DateTime.UtcNow);
        var adjunto = new AdjuntoMensaje(mensaje.Id, "aptitud.pdf", "application/pdf", 2, archivoUrl);
        _contexto.ListaMensajes.Add(mensaje);
        _contexto.ListaAdjuntosMensaje.Add(adjunto);
        return adjunto;
    }

    [Fact]
    public async Task La_procedencia_de_un_pdf_exige_hilo_version_ingesta_y_permisos_sin_repartir_el_adjunto()
    {
        var adjunto = Sembrar();
        var mensaje = _contexto.ListaMensajes.Single();
        foreach (var fila in new EntidadConTenant[] { adjunto, mensaje, _conversacion })
            typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(fila, _tenant);
        var origen = new ReferenciaAdjuntoRecibido(_conversacion.Id, adjunto.Id, adjunto.Version);
        var consulta = new ObtenerProcedenciaAdjuntoQuery(_tenant, _empresaConversacionId, origen);
        Task<ProcedenciaAdjuntoDto?> Leer(ObtenerProcedenciaAdjuntoQuery peticion, bool interno = true,
            IAlcanceDatosService? alcance = null, string rol = "GestorCae") =>
            new ObtenerProcedenciaAdjuntoQueryHandler(_contexto, alcance ?? Total(),
                new CurrentUserServiceFalso(Guid.NewGuid(), rol), new PoliticaNotaInternaFalsa(interno),
                new TenantActualFijo(_tenant), TimeProvider.System).Handle(peticion, default);

        (await Leer(consulta)).Should().BeNull();
        var fecha = DateTime.UtcNow;
        adjunto.RegistrarIngesta(fecha);
        (await Leer(consulta)).Should().Be(new ProcedenciaAdjuntoDto(origen, mensaje.Id, fecha));
        (await Leer(consulta, interno: false)).Should().BeNull();
        (await Leer(consulta, alcance: SinCartera())).Should().BeNull();
        (await Leer(consulta, rol: "Cliente")).Should().BeNull();
        (await Leer(consulta with { EmpresaId = Guid.NewGuid() })).Should().BeNull();
        (await Leer(consulta with { TenantPropietarioId = Guid.NewGuid() })).Should().BeNull();
        (await Leer(consulta with { Referencia = origen with { Version = Guid.NewGuid() } })).Should().BeNull();
        adjunto.EstaPendiente.Should().BeTrue();
        adjunto.FijarDestino(null, _empresaConversacionId, null);
        (await Leer(consulta)).Should().BeNull();
    }

    private static AlcanceDatosServiceFalso Total() => new();
    private AlcanceDatosServiceFalso SoloLaConversacion() => new(tieneAccesoTotal: false, empresaIdsVisibles: [_empresaConversacionId], empresaIdsParaGestion: [_empresaConversacionId]);
    private AlcanceDatosServiceFalso SinTrabajadores() => new(tieneAccesoTotal: false, trabajadorIdsVisibles: [], empresaIdsVisibles: [_empresaConversacionId], empresaIdsParaGestion: [_empresaConversacionId]);
    private static AlcanceDatosServiceFalso SinCartera() => new(tieneAccesoTotal: false);

    private FijarDestinoAdjuntoCommandHandler Fijar(AlcanceDatosServiceFalso alcance) => new(
        _contexto, _trabajadores, _empresas, new TiposDocumentoVacio(), new AdjuntoRepositorioFalso(_contexto), alcance, _unitOfWork);

    private ResolverAdjuntoCommandHandler Resolver(AlcanceDatosServiceFalso alcance, Guid? usuarioId = null) => new(
        _contexto, new AdjuntoRepositorioFalso(_contexto), _eventos, alcance,
        new CurrentUserServiceFalso(usuarioId ?? Guid.NewGuid()), _unitOfWork);

    private AsignarAdjuntosLoteCommandHandler Lote(AlcanceDatosServiceFalso alcance, IMediator mediador) => new(
        _contexto, alcance, mediador, NullLogger<AsignarAdjuntosLoteCommandHandler>.Instance);

    private ObtenerRepartoAdjuntosQueryHandler Consulta(AlcanceDatosServiceFalso alcance, bool puedeLeer = true) => new(
        _contexto, alcance, new PoliticaNotaInternaFalsa(puedeLeer), _documentos, new ProyectosQueryContextFalso(), new SesionPrivilegiadaAusenteFalsa(),
        LecturaConVisibilidadPruebas.Sobre(_contexto));

    private sealed class SesionPrivilegiadaAusenteFalsa : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) => Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) => Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }

    [Fact]
    public async Task Fijar_destino_guarda_una_Empresa_del_Tenant()
    {
        var adjunto = Sembrar();
        var empresa = new Empresa("Andamios del Norte");
        _empresas.ListaEmpresas.Add(empresa);

        var resultado = await Fijar(Total()).Handle(new FijarDestinoAdjuntoCommand(adjunto.Id, null, empresa.Id, null), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        adjunto.DestinoEmpresaId.Should().Be(empresa.Id);
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Con_acceso_total_un_destino_que_no_esta_en_el_Tenant_se_rechaza()
    {
        var adjunto = Sembrar();

        var conEmpresa = await Fijar(Total()).Handle(new FijarDestinoAdjuntoCommand(adjunto.Id, null, Guid.NewGuid(), null), CancellationToken.None);
        var conTrabajador = await Fijar(Total()).Handle(new FijarDestinoAdjuntoCommand(adjunto.Id, Guid.NewGuid(), null, null), CancellationToken.None);

        conEmpresa.Error.Codigo.Should().Be("Adjunto.DestinoNoValido");
        conTrabajador.Error.Codigo.Should().Be("Adjunto.DestinoNoValido");
        adjunto.DestinoEmpresaId.Should().BeNull();
        adjunto.DestinoTrabajadorId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_destino_fuera_de_la_cartera_se_rechaza_aunque_exista()
    {
        var adjunto = Sembrar();
        var ajena = new Empresa("Montajes del Sur");
        _empresas.ListaEmpresas.Add(ajena);

        var resultado = await Fijar(SoloLaConversacion()).Handle(new FijarDestinoAdjuntoCommand(adjunto.Id, null, ajena.Id, null), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Adjunto.DestinoNoValido");
        adjunto.DestinoEmpresaId.Should().BeNull();
    }

    [Fact]
    public async Task Un_Trabajador_de_la_cartera_es_destino_y_uno_de_fuera_no()
    {
        var adjunto = Sembrar();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Marco", "Rivas", "11223344B");
        _trabajadores.ListaTrabajadores.Add(trabajador);

        var fuera = await Fijar(SinTrabajadores()).Handle(new FijarDestinoAdjuntoCommand(adjunto.Id, trabajador.Id, null, null), CancellationToken.None);
        fuera.Error.Codigo.Should().Be("Adjunto.DestinoNoValido");
        adjunto.DestinoTrabajadorId.Should().BeNull();

        var dentro = await Fijar(Total()).Handle(new FijarDestinoAdjuntoCommand(adjunto.Id, trabajador.Id, null, null), CancellationToken.None);
        dentro.EsExitoso.Should().BeTrue();
        adjunto.DestinoTrabajadorId.Should().Be(trabajador.Id);
    }

    [Fact]
    public async Task Un_tipo_de_documento_inexistente_se_rechaza()
    {
        var adjunto = Sembrar();

        var resultado = await Fijar(Total()).Handle(new FijarDestinoAdjuntoCommand(adjunto.Id, null, null, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Adjunto.TipoNoValido");
    }

    [Fact]
    public async Task Sobre_una_conversacion_fuera_de_la_cartera_nada_se_lee_ni_se_escribe()
    {
        var adjunto = Sembrar();
        adjunto.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var propuesta = (adjunto.DestinoTrabajadorId, adjunto.DestinoEmpresaId, adjunto.TipoDocumentoPropuestoId);
        var mediador = new MediadorDelLote();

        (await Fijar(SinCartera()).Handle(new FijarDestinoAdjuntoCommand(adjunto.Id, null, null, null), CancellationToken.None))
            .Error.Codigo.Should().Be("Adjunto.NoEncontrado");
        (await Resolver(SinCartera()).Handle(new ResolverAdjuntoCommand(adjunto.Id, ResolucionAdjunto.Descartar), CancellationToken.None))
            .Error.Codigo.Should().Be("Adjunto.NoEncontrado");
        (await Lote(SinCartera(), mediador).Handle(
            new AsignarAdjuntosLoteCommand(_conversacion.Id, [Item(adjunto)]), CancellationToken.None))
            .Error.Codigo.Should().Be("Conversacion.NoEncontrada");
        (await Consulta(SinCartera()).Handle(new ObtenerRepartoAdjuntosQuery(_conversacion.Id), CancellationToken.None)).Should().BeEmpty();

        adjunto.EstaPendiente.Should().BeTrue();
        (adjunto.DestinoTrabajadorId, adjunto.DestinoEmpresaId, adjunto.TipoDocumentoPropuestoId).Should().Be(propuesta);
        mediador.Enviados.Should().BeEmpty("fuera de la cartera el lote no llega a ningún alta");
        _unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_adjunto_saliente_no_se_reparte()
    {
        var adjunto = Sembrar(DireccionMensaje.Saliente);

        (await Fijar(Total()).Handle(new FijarDestinoAdjuntoCommand(adjunto.Id, null, null, null), CancellationToken.None))
            .Error.Codigo.Should().Be("Adjunto.NoEntrante");
        (await Resolver(Total()).Handle(new ResolverAdjuntoCommand(adjunto.Id, ResolucionAdjunto.Descartar), CancellationToken.None))
            .Error.Codigo.Should().Be("Adjunto.NoEntrante");
        (await Consulta(Total()).Handle(new ObtenerRepartoAdjuntosQuery(_conversacion.Id), CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Rechazar_deja_estado_autor_y_evento_y_reabrir_lo_deshace()
    {
        var adjunto = Sembrar();
        var usuarioId = Guid.NewGuid();

        var rechazo = await Resolver(Total(), usuarioId).Handle(
            new ResolverAdjuntoCommand(adjunto.Id, ResolucionAdjunto.Rechazar, "Caducado"), CancellationToken.None);

        rechazo.EsExitoso.Should().BeTrue();
        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Rechazado);
        adjunto.ResueltoPorUsuarioId.Should().Be(usuarioId);
        var evento = _eventos.Eventos.Should().ContainSingle().Subject;
        evento.Tipo.Should().Be(TipoEventoConversacion.AdjuntoRechazado);
        evento.ReferenciaId.Should().Be(adjunto.Id);

        var reapertura = await Resolver(Total()).Handle(new ResolverAdjuntoCommand(adjunto.Id, ResolucionAdjunto.Reabrir), CancellationToken.None);

        reapertura.EsExitoso.Should().BeTrue();
        adjunto.EstaPendiente.Should().BeTrue();
        _eventos.Eventos.Last().Tipo.Should().Be(TipoEventoConversacion.AdjuntoReabierto);
    }

    [Theory]
    [InlineData(ResolucionAdjunto.Rechazar, "Motivo")]
    [InlineData(ResolucionAdjunto.Descartar, null)]
    [InlineData(ResolucionAdjunto.Reabrir, null)]
    public async Task Un_adjunto_asignado_no_admite_ninguna_resolucion(ResolucionAdjunto resolucion, string? motivo)
    {
        var adjunto = Sembrar();
        adjunto.MarcarAsignado(Guid.NewGuid(), null, DateTime.UtcNow);

        var resultado = await Resolver(Total()).Handle(new ResolverAdjuntoCommand(adjunto.Id, resolucion, motivo), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Adjunto.EstadoNoValido");
        _eventos.Eventos.Should().BeEmpty();
    }

    [Fact]
    public void Rechazar_sin_motivo_no_pasa_la_validacion()
    {
        var validador = new ResolverAdjuntoCommandValidator();

        validador.Validate(new ResolverAdjuntoCommand(Guid.NewGuid(), ResolucionAdjunto.Rechazar)).IsValid.Should().BeFalse();
        validador.Validate(new ResolverAdjuntoCommand(Guid.NewGuid(), ResolucionAdjunto.Descartar)).IsValid.Should().BeTrue();
    }

    /// <summary>La aprobación de una persona que ve el adjunto tal como está ahora: su propuesta de este instante.</summary>
    private static AdjuntoAAsignar Item(AdjuntoMensaje adjunto) => new(
        adjunto.Id, adjunto.TipoDocumentoPropuestoId, adjunto.DestinoTrabajadorId, adjunto.DestinoEmpresaId, new DateOnly(2026, 10, 1), null, false);

    private static AdjuntoAAsignar Aprobado(Guid tipoId, Guid? trabajadorId = null, Guid? empresaId = null) =>
        new(Guid.NewGuid(), tipoId, trabajadorId, empresaId, new DateOnly(2026, 10, 1), null, false);

    /// <summary>
    /// El lote tal como lo recibe el handler desde la tubería de MediatR: primero el validador real del comando y, solo si lo
    /// pasa, el handler. <paramref name="llegoAlHandler"/> dice si el validador lo dejó pasar.
    /// </summary>
    private async Task<Result<IReadOnlyList<ResultadoAsignacionAdjunto>>> LotePorLaTuberia(
        MediadorDelLote mediador, AsignarAdjuntosLoteCommand comando, Action? llegoAlHandler = null) =>
        await new ValidationBehavior<AsignarAdjuntosLoteCommand, Result<IReadOnlyList<ResultadoAsignacionAdjunto>>>(
                [new AsignarAdjuntosLoteCommandValidator()])
            .Handle(comando, ct =>
            {
                llegoAlHandler?.Invoke();
                return Lote(Total(), mediador).Handle(comando, ct);
            }, CancellationToken.None);

    [Fact]
    public async Task El_lote_confirma_el_general_solo_para_el_adjunto_marcado()
    {
        var primero = Sembrar();
        primero.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var segundo = Sembrar();
        segundo.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var mediador = new MediadorDelLote();
        var lote = new AsignarAdjuntosLoteCommand(_conversacion.Id,
            [Item(primero) with { GeneralConfirmado = true }, Item(segundo)]);

        (await LotePorLaTuberia(mediador, lote)).EsExitoso.Should().BeTrue();
        mediador.Enviados.Select(c => c.GeneralConfirmado).Should().Equal(true, false);
    }

    [Fact]
    public async Task El_lote_asigna_lo_que_puede_y_dice_que_paso_con_cada_adjunto()
    {
        // Todos los elementos llevan un tipo y un único destino aprobados (pasan el validador): lo que decide cada resultado es
        // el estado del adjunto en el servidor, no la forma del lote.
        var coincide = Sembrar();
        coincide.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var cambiado = Sembrar();
        cambiado.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var aprobadoCambiado = Item(cambiado);
        cambiado.FijarDestino(Guid.NewGuid(), null, aprobadoCambiado.TipoDocumentoId);
        var resuelto = Sembrar();
        resuelto.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        resuelto.Descartar(Guid.NewGuid(), DateTime.UtcNow);
        var deOtroHilo = Sembrar(conversacion: new Conversacion("Otro hilo", empresaId: _empresaConversacionId));
        deOtroHilo.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var rechazadoPorElAlta = Sembrar();
        rechazadoPorElAlta.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var saliente = Sembrar(DireccionMensaje.Saliente);
        saliente.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var mediador = new MediadorDelLote { RechazarAdjuntoId = rechazadoPorElAlta.Id };

        var resultado = await LotePorLaTuberia(mediador, new AsignarAdjuntosLoteCommand(_conversacion.Id,
            [Item(coincide), aprobadoCambiado, Item(resuelto), Item(deOtroHilo), Item(rechazadoPorElAlta), Item(saliente)]));

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoAsignacionAdjunto.Asignado, EstadoAsignacionAdjunto.Conflicto, EstadoAsignacionAdjunto.NoAsignado,
            EstadoAsignacionAdjunto.NoAsignado, EstadoAsignacionAdjunto.NoAsignado, EstadoAsignacionAdjunto.NoAsignado);
        resultado.Valor[1].Detalle.Should().Be(AsignarAdjuntosLoteCommandHandler.PropuestaCambiada);
        resultado.Valor[2].Detalle.Should().Be("Este adjunto ya está resuelto.");
        resultado.Valor[3].Detalle.Should().Be("Este adjunto no pertenece a la conversación.");
        resultado.Valor[4].Detalle.Should().Be("Sin hueco en el alta.");
        resultado.Valor[5].Detalle.Should().Be("Solo se reparten los adjuntos recibidos.");
        mediador.Enviados.Select(c => c.AdjuntoId).Should().Equal(coincide.Id, rechazadoPorElAlta.Id);
    }

    [Theory]
    [InlineData("sin destino")]
    [InlineData("sin tipo")]
    public async Task Un_elemento_sin_destino_o_sin_tipo_aprobados_rechaza_el_lote_entero_antes_del_handler(string falta)
    {
        var bueno = Sembrar();
        bueno.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var incompleto = Sembrar();
        if (falta == "sin tipo") incompleto.FijarDestino(Guid.NewGuid(), null, null);
        var mediador = new MediadorDelLote();
        var llego = false;

        var accion = () => LotePorLaTuberia(mediador,
            new AsignarAdjuntosLoteCommand(_conversacion.Id, [Item(bueno), Item(incompleto)]), () => llego = true);

        var rechazo = (await accion.Should().ThrowAsync<ValidationException>()).Which;
        rechazo.Errors.Should().ContainSingle(e => e.ErrorMessage.Contains("sin destino o sin tipo de documento revisados"));
        llego.Should().BeFalse("el lote no es por elementos cuando la aprobación viene incompleta: no llega al handler");
        mediador.Enviados.Should().BeEmpty("ni el elemento completo se da de alta");
        bueno.EstaPendiente.Should().BeTrue();
    }

    [Fact]
    public async Task Sin_la_tuberia_de_validacion_el_handler_tampoco_da_de_alta_un_elemento_sin_destino_o_sin_tipo()
    {
        // Defensa interna para quien llame al handler sin pasar por el validador (que ya rechaza el lote entero).
        var sinDestino = Sembrar();
        var sinTipo = Sembrar();
        sinTipo.FijarDestino(Guid.NewGuid(), null, null);
        var mediador = new MediadorDelLote();

        var resultado = await Lote(Total(), mediador).Handle(
            new AsignarAdjuntosLoteCommand(_conversacion.Id, [Item(sinDestino), Item(sinTipo)]), CancellationToken.None);

        resultado.Valor.Select(r => (r.Estado, r.Detalle)).Should().Equal(
            (EstadoAsignacionAdjunto.NoAsignado, "Este adjunto no tiene destino."),
            (EstadoAsignacionAdjunto.NoAsignado, "Este adjunto no tiene tipo de documento."));
        mediador.Enviados.Should().BeEmpty();
    }

    // ---------- Autorización real de escritura ----------

    /// <summary>
    /// Cada comando del reparto pasa por <see cref="AutorizacionEscrituraBehavior{TRequest, TResponse}"/>, el de la tubería real,
    /// con el rol efectivo indicado; si lo deja pasar, se ejecuta su handler de verdad.
    /// </summary>
    private async Task<(string? CodigoError, bool LlegoAlHandler)> ComandoDelRepartoConRol(string comando, string rol)
    {
        var adjunto = Sembrar();
        adjunto.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), rol);
        var llego = false;

        static Task<TResponse> Autorizar<TRequest, TResponse>(
            ICurrentUserService usuario, TRequest peticion, Func<CancellationToken, Task<TResponse>> handler) where TRequest : notnull =>
            new AutorizacionEscrituraBehavior<TRequest, TResponse>(usuario, new SesionPrivilegiadaAusente(), new TenantActualFijo(Guid.NewGuid()))
                .Handle(peticion, ct => handler(ct), CancellationToken.None);

        if (comando == nameof(FijarDestinoAdjuntoCommand))
        {
            var fijar = new FijarDestinoAdjuntoCommand(adjunto.Id, null, null, null);
            var r = await Autorizar(usuario, fijar, ct => { llego = true; return Fijar(Total()).Handle(fijar, ct); });
            return (r.EsFallido ? r.Error.Codigo : null, llego);
        }

        if (comando == nameof(ResolverAdjuntoCommand))
        {
            var resolver = new ResolverAdjuntoCommand(adjunto.Id, ResolucionAdjunto.Descartar);
            var r = await Autorizar(usuario, resolver, ct => { llego = true; return Resolver(Total()).Handle(resolver, ct); });
            return (r.EsFallido ? r.Error.Codigo : null, llego);
        }

        var lote = new AsignarAdjuntosLoteCommand(_conversacion.Id, [Item(adjunto)]);
        var resultado = await Autorizar(usuario, lote, ct => { llego = true; return Lote(Total(), new MediadorDelLote()).Handle(lote, ct); });
        return (resultado.EsFallido ? resultado.Error.Codigo : null, llego);
    }

    [Theory]
    [InlineData(nameof(FijarDestinoAdjuntoCommand))]
    [InlineData(nameof(ResolverAdjuntoCommand))]
    [InlineData(nameof(AsignarAdjuntosLoteCommand))]
    public async Task Con_rol_Consulta_la_autorizacion_de_escritura_rechaza_el_comando_del_reparto_sin_llegar_al_handler(string comando)
    {
        var (codigo, llego) = await ComandoDelRepartoConRol(comando, "Consulta");

        codigo.Should().Be("Autorizacion.SoloLectura");
        llego.Should().BeFalse();
        _unitOfWork.VecesGuardado.Should().Be(0);
        _eventos.Eventos.Should().BeEmpty();

        // Control: con un rol de escritura la misma petición sí llega al handler, así que el rechazo es por el rol.
        var (_, llegoConGestor) = await ComandoDelRepartoConRol(comando, "GestorCae");
        llegoConGestor.Should().BeTrue();
    }

    [Fact]
    public async Task El_lote_solo_manda_la_asignacion_y_con_el_destino_guardado()
    {
        var adjunto = Sembrar();
        var trabajadorId = Guid.NewGuid();
        var tipoId = Guid.NewGuid();
        adjunto.FijarDestino(trabajadorId, null, tipoId);
        var mediador = new MediadorDelLote();

        await Lote(Total(), mediador).Handle(new AsignarAdjuntosLoteCommand(_conversacion.Id, [Item(adjunto)]), CancellationToken.None);

        mediador.OtrasPeticiones.Should().BeEmpty("el lote no envía nada: su única orden es la asignación");
        var enviado = mediador.Enviados.Should().ContainSingle().Subject;
        enviado.TrabajadorId.Should().Be(trabajadorId);
        enviado.TipoDocumentoId.Should().Be(tipoId);
        enviado.FechaEmision.Should().Be(new DateOnly(2026, 10, 1));
    }

    [Fact]
    public async Task Una_excepcion_en_un_adjunto_no_pierde_el_resto_del_lote()
    {
        var primero = Sembrar();
        primero.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var invalido = Sembrar();
        invalido.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var sinRespuesta = Sembrar();
        sinRespuesta.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var ultimo = Sembrar();
        ultimo.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var mediador = new MediadorDelLote
        {
            ExcepcionPorAdjunto =
            {
                [invalido.Id] = new ValidationException([new ValidationFailure("FechaEmision", "Fecha no válida.")]),
                [sinRespuesta.Id] = new InvalidOperationException("Fallo tras guardar.")
            }
        };

        var resultado = await Lote(Total(), mediador).Handle(new AsignarAdjuntosLoteCommand(_conversacion.Id,
            [Item(primero), Item(invalido), Item(sinRespuesta), Item(ultimo)]), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoAsignacionAdjunto.Asignado, EstadoAsignacionAdjunto.NoAsignado, EstadoAsignacionAdjunto.Error, EstadoAsignacionAdjunto.Asignado);
        resultado.Valor[1].Detalle.Should().Be("Fecha no válida.");
        resultado.Valor[2].DocumentoId.Should().BeNull();
        resultado.Valor[2].Detalle.Should().Be("No se pudo completar. Comprueba el estado del adjunto.");
    }

    [Fact]
    public void El_lote_tiene_tope_y_no_admite_repetidos()
    {
        var validador = new AsignarAdjuntosLoteCommandValidator();
        var repetido = Aprobado(Guid.NewGuid(), trabajadorId: Guid.NewGuid());
        var demasiados = Enumerable.Range(0, AsignarAdjuntosLoteCommandValidator.MaximoAdjuntos + 1)
            .Select(_ => Aprobado(Guid.NewGuid(), trabajadorId: Guid.NewGuid())).ToList();

        validador.Validate(new AsignarAdjuntosLoteCommand(Guid.NewGuid(), [repetido, repetido])).IsValid.Should().BeFalse();
        validador.Validate(new AsignarAdjuntosLoteCommand(Guid.NewGuid(), demasiados)).IsValid.Should().BeFalse();
        validador.Validate(new AsignarAdjuntosLoteCommand(Guid.NewGuid(), [repetido])).IsValid.Should().BeTrue();
        validador.Validate(new AsignarAdjuntosLoteCommand(Guid.NewGuid(), null!)).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Cada_adjunto_del_lote_lleva_el_tipo_y_un_unico_destino_aprobados()
    {
        var validador = new AsignarAdjuntosLoteCommandValidator();
        var tipoId = Guid.NewGuid();

        validador.Validate(new AsignarAdjuntosLoteCommand(Guid.NewGuid(), [Aprobado(tipoId, empresaId: Guid.NewGuid())])).IsValid.Should().BeTrue();
        validador.Validate(new AsignarAdjuntosLoteCommand(Guid.NewGuid(), [Aprobado(tipoId)])).IsValid.Should().BeFalse("sin destino aprobado");
        validador.Validate(new AsignarAdjuntosLoteCommand(Guid.NewGuid(), [Aprobado(tipoId, Guid.NewGuid(), Guid.NewGuid())]))
            .IsValid.Should().BeFalse("un destino es un Trabajador o una Empresa, no los dos");
        validador.Validate(new AsignarAdjuntosLoteCommand(Guid.NewGuid(), [Aprobado(Guid.Empty, trabajadorId: Guid.NewGuid())]))
            .IsValid.Should().BeFalse("sin tipo aprobado");
        validador.Validate(new AsignarAdjuntosLoteCommand(Guid.NewGuid(), [Aprobado(tipoId, trabajadorId: Guid.NewGuid()) with { TipoDocumentoId = null }]))
            .IsValid.Should().BeFalse("sin tipo aprobado");
    }

    [Theory]
    [InlineData("trabajador")]
    [InlineData("empresa")]
    [InlineData("tipo")]
    [InlineData("retirada")]
    public async Task Una_aprobacion_que_ya_no_es_la_propuesta_vigente_es_un_conflicto_sin_Documento(string cambio)
    {
        var adjunto = await SembrarConArchivo();
        var trabajadorId = Guid.NewGuid();
        var tipoId = Guid.NewGuid();
        adjunto.FijarDestino(trabajadorId, null, tipoId);
        var aprobado = Item(adjunto);
        // Otra sesión cambia la propuesta después de que la persona la viera y antes de que el lote llegue al servidor.
        CambiarPropuesta(adjunto, cambio, trabajadorId, tipoId);
        var propuestaNueva = (adjunto.DestinoTrabajadorId, adjunto.DestinoEmpresaId, adjunto.TipoDocumentoPropuestoId);
        var alta = new AltaDeDocumentoFalsa();
        var mediador = new MediadorDelLote { Alta = comando => Handler(alta).Handle(comando, CancellationToken.None) };

        var resultado = await Lote(Total(), mediador).Handle(new AsignarAdjuntosLoteCommand(_conversacion.Id, [aprobado]), CancellationToken.None);

        var fila = resultado.Valor.Should().ContainSingle().Subject;
        fila.Estado.Should().Be(EstadoAsignacionAdjunto.Conflicto);
        fila.DocumentoId.Should().BeNull();
        fila.Detalle.Should().Be(AsignarAdjuntosLoteCommandHandler.PropuestaCambiada);
        mediador.Enviados.Should().BeEmpty("no llega al alta con una propuesta que la persona no vio");
        alta.Recibido.Should().BeNull("no se crea ni se renueva ningún Documento");
        _almacen.ArchivosGuardados.Should().Be(1, "no llega a copiar el archivo");
        adjunto.EstaPendiente.Should().BeTrue();
        adjunto.DocumentoId.Should().BeNull();
        (adjunto.DestinoTrabajadorId, adjunto.DestinoEmpresaId, adjunto.TipoDocumentoPropuestoId).Should().Be(propuestaNueva);
    }

    [Fact]
    public async Task Una_aprobacion_que_coincide_con_la_propuesta_vigente_da_de_alta_el_Documento_con_ella()
    {
        var adjunto = await SembrarConArchivo();
        var empresaId = Guid.NewGuid();
        var tipoId = Guid.NewGuid();
        adjunto.FijarDestino(null, empresaId, tipoId);
        var alta = new AltaDeDocumentoFalsa();
        var mediador = new MediadorDelLote { Alta = comando => Handler(alta).Handle(comando, CancellationToken.None) };

        var resultado = await Lote(Total(), mediador).Handle(new AsignarAdjuntosLoteCommand(_conversacion.Id, [Item(adjunto)]), CancellationToken.None);

        var fila = resultado.Valor.Should().ContainSingle().Subject;
        fila.Estado.Should().Be(EstadoAsignacionAdjunto.Asignado);
        fila.DocumentoId.Should().NotBeNull().And.Be(adjunto.DocumentoId);
        var enviado = mediador.Enviados.Should().ContainSingle().Subject;
        (enviado.TipoDocumentoId, enviado.TrabajadorId, enviado.EmpresaId, enviado.AplicaPropuestaFijada).Should().Be((tipoId, (Guid?)null, (Guid?)empresaId, true));
        alta.Recibido.Should().BeOfType<CrearDocumentoCommand>();
    }

    [Fact]
    public async Task La_consulta_devuelve_estado_por_adjunto_y_se_cierra_a_quien_no_lee_lo_interno()
    {
        var adjunto = Sembrar();
        adjunto.Rechazar("Caducado", Guid.NewGuid(), DateTime.UtcNow);

        var interna = await Consulta(Total()).Handle(new ObtenerRepartoAdjuntosQuery(_conversacion.Id), CancellationToken.None);
        var portal = await Consulta(Total(), puedeLeer: false).Handle(new ObtenerRepartoAdjuntosQuery(_conversacion.Id), CancellationToken.None);

        var fila = interna.Should().ContainSingle().Subject;
        fila.Estado.Should().Be(EstadoRepartoAdjunto.Rechazado);
        fila.MotivoRechazo.Should().Be("Caducado");
        portal.Should().BeEmpty();
    }

    [Fact]
    public async Task El_reparto_deja_fuera_la_imagen_en_linea_de_un_mensaje_pero_sigue_resolviendose_por_su_Id()
    {
        // Un mismo mensaje con la firma en línea y un PDF adjuntado: el reparto trae solo el PDF. Sin el filtro trae los dos.
        var pdf = Sembrar();
        var enLinea = new AdjuntoMensaje(pdf.MensajeId, "firma.png", "image/png", 2, "clave-firma", isInline: true);
        _contexto.ListaAdjuntosMensaje.Add(enLinea);

        var filas = await Consulta(Total()).Handle(new ObtenerRepartoAdjuntosQuery(_conversacion.Id), CancellationToken.None);

        filas.Should().ContainSingle().Which.Id.Should().Be(pdf.Id);
        // Un DNI pegado se reparte desde el adjunto del mensaje: la lectura por Id del reparto no lo esconde.
        (await Resolver(Total()).Handle(new ResolverAdjuntoCommand(enLinea.Id, ResolucionAdjunto.Descartar), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        enLinea.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Descartado);
    }

    [Fact]
    public async Task El_lote_relee_cada_adjunto_y_no_asigna_una_propuesta_cambiada_a_mitad_del_lote()
    {
        var primero = Sembrar();
        primero.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var cambiado = Sembrar();
        cambiado.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var resuelto = Sembrar();
        resuelto.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var trabajadorNuevo = Guid.NewGuid();
        var tipoNuevo = Guid.NewGuid();
        var mediador = new MediadorDelLote
        {
            Alta = comando =>
            {
                if (comando.AdjuntoId == primero.Id)
                {
                    cambiado.FijarDestino(trabajadorNuevo, null, tipoNuevo);
                    resuelto.Descartar(Guid.NewGuid(), DateTime.UtcNow);
                }
                return Task.FromResult(Result.Exito(Guid.NewGuid()));
            }
        };

        var resultado = await Lote(Total(), mediador).Handle(new AsignarAdjuntosLoteCommand(_conversacion.Id,
            [Item(primero), Item(cambiado), Item(resuelto)]), CancellationToken.None);

        // La propuesta cambiada por otra sesión no es la que se aprobó: conflicto, sin alta, aunque la nueva sea completa.
        mediador.Enviados.Select(c => c.AdjuntoId).Should().Equal(primero.Id);
        mediador.Enviados.Should().OnlyContain(c => c.AplicaPropuestaFijada);
        resultado.Valor.Select(r => r.Estado).Should().Equal(
            EstadoAsignacionAdjunto.Asignado, EstadoAsignacionAdjunto.Conflicto, EstadoAsignacionAdjunto.NoAsignado);
        resultado.Valor[1].DocumentoId.Should().BeNull();
        cambiado.DestinoTrabajadorId.Should().Be(trabajadorNuevo);
        cambiado.TipoDocumentoPropuestoId.Should().Be(tipoNuevo);
        resultado.Valor[2].Detalle.Should().Be("Este adjunto ya está resuelto.");
    }

    [Fact]
    public async Task Asignar_suelto_no_repite_sobre_un_adjunto_resuelto()
    {
        var adjunto = await SembrarConArchivo();
        adjunto.MarcarAsignado(Guid.NewGuid(), null, DateTime.UtcNow);
        var alta = new AltaDeDocumentoFalsa();

        var resultado = await Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Adjunto.YaResuelto");
        alta.Recibido.Should().BeNull();
        _almacen.ArchivosGuardados.Should().Be(1);
    }

    [Fact]
    public async Task El_alta_suelta_deja_el_adjunto_asignado_al_Id_que_reservo_para_el_Documento()
    {
        var adjunto = await SembrarConArchivo();
        var trabajadorId = Guid.NewGuid();
        var tipoId = Guid.NewGuid();
        var usuarioId = Guid.NewGuid();
        var alta = new AltaDeDocumentoFalsa { Adjunto = adjunto };

        var resultado = await Handler(alta, usuarioId).Handle(Comando(adjunto, trabajadorId, null, tipoId), CancellationToken.None);

        var crear = alta.Recibido.Should().BeOfType<CrearDocumentoCommand>().Subject;
        crear.DocumentoIdReservado.Should().Be(resultado.Valor);
        crear.DocumentoIdReservado.Should().NotBeNull().And.NotBe(Guid.Empty);
        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Asignado);
        adjunto.DocumentoId.Should().Be(resultado.Valor);
        adjunto.ResueltoPorUsuarioId.Should().Be(usuarioId);
        adjunto.DestinoTrabajadorId.Should().Be(trabajadorId);
        adjunto.TipoDocumentoPropuestoId.Should().Be(tipoId);
        alta.AdjuntoAsignadoAlGuardar.Should().BeTrue("la transición viaja en el guardado del alta, no después");
        _repositorio.Olvidados.Should().BeEmpty();
    }

    [Fact]
    public async Task Renovar_desde_el_adjunto_tambien_reserva_el_Id_del_Documento_que_nace()
    {
        var adjunto = await SembrarConArchivo();
        var empresaId = Guid.NewGuid();
        var tipoId = Guid.NewGuid();
        var vigente = Documento.DeEmpresa(empresaId, tipoId, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 1, 1)), "vigente", null);
        _documentos.ListaDocumentos.Add(vigente);
        var alta = new AltaDeDocumentoFalsa();

        var resultado = await Handler(alta).Handle(Comando(adjunto, null, empresaId, tipoId), CancellationToken.None);

        var renovar = alta.Recibido.Should().BeOfType<RenovarDocumentoCommand>().Subject;
        renovar.Id.Should().Be(vigente.Id);
        renovar.DocumentoIdReservado.Should().Be(resultado.Valor);
        adjunto.DocumentoId.Should().Be(resultado.Valor);
    }

    /// <summary>D6 (2026-10-03): con dos Documentos válidos del mismo titular y tipo no se elige en silencio; elige la persona.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_dos_Documentos_vigentes_no_renueva_ninguno_sin_que_se_elija(bool deTrabajador)
    {
        var adjunto = await SembrarConArchivo();
        var (titularId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        Vigente(titularId, tipoId, deTrabajador, emitidoHaceDias: 200);
        Vigente(titularId, tipoId, deTrabajador, emitidoHaceDias: 100);
        var alta = new AltaDeDocumentoFalsa();

        var resultado = await Handler(alta).Handle(
            Comando(adjunto, deTrabajador ? titularId : null, deTrabajador ? null : titularId, tipoId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Adjunto.VariosDocumentosVigentes");
        alta.Recibido.Should().BeNull("no se da de alta ni se renueva nada");
        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Pendiente);
        _almacen.ArchivosGuardados.Should().Be(1, "solo está el archivo del adjunto: no se copia nada");
    }

    /// <summary>Con un vencido y un válido manda la regla fija de <see cref="DocumentoEfectivo"/>, devuelva la base las filas como las devuelva.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_un_Documento_vencido_y_otro_vigente_renueva_siempre_el_vigente(bool elVencidoVaPrimero)
    {
        var adjunto = await SembrarConArchivo();
        var (empresaId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        // El vencido se emitió después: así tampoco vale quedarse con el más reciente.
        var vencido = Vencido(empresaId, tipoId, emitidoHaceDias: 50);
        var vigente = Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 200);
        if (!elVencidoVaPrimero) _documentos.ListaDocumentos.Reverse();
        var alta = new AltaDeDocumentoFalsa();

        var resultado = await Handler(alta).Handle(Comando(adjunto, null, empresaId, tipoId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        alta.Recibido.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(vigente.Id).And.NotBe(vencido.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_solo_vencidos_renueva_siempre_el_emitido_mas_tarde(bool elAntiguoVaPrimero)
    {
        var adjunto = await SembrarConArchivo();
        var (empresaId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        Vencido(empresaId, tipoId, emitidoHaceDias: 300);
        var reciente = Vencido(empresaId, tipoId, emitidoHaceDias: 50);
        if (!elAntiguoVaPrimero) _documentos.ListaDocumentos.Reverse();
        var alta = new AltaDeDocumentoFalsa();

        await Handler(alta).Handle(Comando(adjunto, null, empresaId, tipoId), CancellationToken.None);

        alta.Recibido.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(reciente.Id);
    }

    /// <summary>Otra sesión lo sustituye entre la elección y la renovación: es el mismo conflicto que si ya no estuviera al elegir.</summary>
    [Fact]
    public async Task Si_el_Documento_se_sustituye_antes_de_renovarlo_es_conflicto()
    {
        var adjunto = await SembrarConArchivo();
        var (empresaId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 200);

        var resultado = await Handler(new AltaDeDocumentoFalsa { Fallo = DocumentoEnHistorial.NuevoError() })
            .Handle(Comando(adjunto, null, empresaId, tipoId), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto);
        _almacen.ArchivosGuardados.Should().Be(1, "la copia se borra: solo queda el archivo del adjunto");
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public async Task Las_opciones_a_renovar_de_un_Trabajador_exigen_que_este_en_la_cartera(bool enCartera, int esperadas)
    {
        var adjunto = Sembrar();
        var (trabajadorId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        Vigente(trabajadorId, tipoId, deTrabajador: true, emitidoHaceDias: 200);
        Vigente(trabajadorId, tipoId, deTrabajador: true, emitidoHaceDias: 100);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            trabajadorIdsVisibles: enCartera ? [trabajadorId] : [], empresaIdsVisibles: [_empresaConversacionId]);

        var opciones = await Opciones(alcance).Handle(
            new ObtenerDocumentosARenovarDesdeAdjuntoQuery(adjunto.Id, tipoId, trabajadorId, null), CancellationToken.None);

        opciones.Should().HaveCount(esperadas);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task El_adjunto_sin_destino_no_crea_ni_renueva_si_hay_un_especifico(
        bool porCentro, bool hayGeneral, bool pideEspecifico)
    {
        var adjunto = await SembrarConArchivo();
        var (empresaId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        if (hayGeneral)
            Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 100);
        var especifico = Documento.DeEmpresa(empresaId, tipoId, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca,
            destinatario: new DestinatarioDocumento(Guid.NewGuid(), porCentro ? Guid.NewGuid() : null));
        _documentos.ListaDocumentos.Add(especifico);
        var opciones = await Opciones(Total()).Handle(
            new ObtenerDocumentosARenovarDesdeAdjuntoQuery(adjunto.Id, tipoId, null, empresaId), CancellationToken.None);
        opciones.Should().BeEmpty();

        var alta = new AltaDeDocumentoFalsa();
        var resultado = await Handler(alta).Handle(Comando(adjunto, null, empresaId, tipoId) with
        {
            DocumentoARenovarId = pideEspecifico ? especifico.Id : null
        }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto);
        alta.Recibido.Should().BeNull();
        adjunto.EstaPendiente.Should().BeTrue();
        _almacen.ArchivosGuardados.Should().Be(1);
    }

    [Fact]
    public async Task Confirmar_el_general_solo_permite_elegir_un_general_del_mismo_sujeto_y_tipo()
    {
        var adjunto = await SembrarConArchivo();
        var (empresaId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        var general = Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 100);
        var especifico = Documento.DeEmpresa(empresaId, tipoId, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca,
            destinatario: new DestinatarioDocumento(Guid.NewGuid(), Guid.NewGuid()));
        _documentos.ListaDocumentos.Add(especifico);

        var opciones = await Opciones(Total()).Handle(
            new ObtenerDocumentosARenovarDesdeAdjuntoQuery(adjunto.Id, tipoId, null, empresaId)
            { GeneralConfirmado = true }, default);
        opciones.Should().ContainSingle().Which.Id.Should().Be(general.Id);

        var alta = new AltaDeDocumentoFalsa();
        var pedido = Comando(adjunto, null, empresaId, tipoId) with { GeneralConfirmado = true };
        var rechazo = await Handler(alta).Handle(pedido with { DocumentoARenovarId = especifico.Id }, default);
        rechazo.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto);
        alta.Recibido.Should().BeNull();
        adjunto.EstaPendiente.Should().BeTrue();

        var aceptado = await Handler(alta).Handle(pedido with { DocumentoARenovarId = general.Id }, default);
        aceptado.EsExitoso.Should().BeTrue();
        alta.Recibido.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(general.Id);
    }

    [Fact]
    public async Task El_especifico_de_otro_Trabajador_o_tipo_no_impide_renovar_el_general()
    {
        var adjunto = await SembrarConArchivo();
        var (trabajador, tipo) = (Guid.NewGuid(), Guid.NewGuid());
        var general = Vigente(trabajador, tipo, deTrabajador: true, emitidoHaceDias: 100);
        var destino = new DestinatarioDocumento(Guid.NewGuid());
        _documentos.ListaDocumentos.AddRange([
            Documento.DeTrabajador(Guid.NewGuid(), tipo, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, destinatario: destino),
            Documento.DeTrabajador(trabajador, Guid.NewGuid(), DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca, destinatario: destino)
        ]);
        var alta = new AltaDeDocumentoFalsa();

        var resultado = await Handler(alta).Handle(Comando(adjunto, trabajador, null, tipo), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        alta.Recibido.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(general.Id);
    }

    [Fact]
    public async Task Con_dos_Documentos_vigentes_renueva_el_que_elige_la_persona()
    {
        var adjunto = await SembrarConArchivo();
        var (empresaId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        var antiguo = Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 200);
        Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 100);
        var alta = new AltaDeDocumentoFalsa();

        var resultado = await Handler(alta).Handle(
            Comando(adjunto, null, empresaId, tipoId) with { DocumentoARenovarId = antiguo.Id }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        alta.Recibido.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(antiguo.Id);
    }

    /// <summary>
    /// La versión que la persona vio se compara con la que hay al aplicar; sin elección o sin versión no hay nada que comparar. A
    /// RenovarDocumento no se le pasa: la compararía con la que el circuito tuviera rastreada.
    /// </summary>
    [Theory]
    [InlineData(true, "vista", true)]
    [InlineData(true, "otra", false)]
    [InlineData(true, "vacía", true)]
    [InlineData(false, "otra", true)]
    public async Task El_elegido_solo_se_renueva_si_sigue_como_se_vio(bool elegido, string version, bool renueva)
    {
        var adjunto = await SembrarConArchivo();
        var (empresaId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        var documento = Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 200);
        var opciones = await Opciones(Total()).Handle(
            new ObtenerDocumentosARenovarDesdeAdjuntoQuery(adjunto.Id, tipoId, null, empresaId), CancellationToken.None);
        var vista = opciones.Should().ContainSingle().Which.Version;
        vista.Should().Be(documento.Version).And.NotBeEmpty();
        var alta = new AltaDeDocumentoFalsa();

        var resultado = await Handler(alta).Handle(
            Comando(adjunto, null, empresaId, tipoId) with
            {
                DocumentoARenovarId = elegido ? documento.Id : null,
                DocumentoARenovarVersion = version switch { "vista" => vista, "otra" => Guid.NewGuid(), _ => Guid.Empty }
            },
            CancellationToken.None);

        if (renueva)
        {
            alta.Recibido.Should().BeOfType<RenovarDocumentoCommand>().Which.Version.Should().Be(Guid.Empty);
            return;
        }

        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto);
        alta.Recibido.Should().BeNull("no se guarda nada");
        adjunto.EstaPendiente.Should().BeTrue();
    }

    /// <summary>El Id elegido lo pone el cliente: solo vale un Documento operativo del destino ya autorizado y del tipo pedido.</summary>
    [Theory]
    [InlineData("inexistente")]
    [InlineData("otro titular")]
    [InlineData("otro tipo")]
    [InlineData("sustituido")]
    public async Task Un_Documento_elegido_que_no_es_del_destino_y_el_tipo_es_conflicto_y_no_guarda_nada(string caso)
    {
        var adjunto = await SembrarConArchivo();
        var (empresaId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 200);
        var elegidoId = caso switch
        {
            "otro titular" => Vigente(Guid.NewGuid(), tipoId, deTrabajador: false, emitidoHaceDias: 100).Id,
            "otro tipo" => Vigente(empresaId, Guid.NewGuid(), deTrabajador: false, emitidoHaceDias: 100).Id,
            "sustituido" => Sustituido(empresaId, tipoId).Id,
            _ => Guid.NewGuid()
        };
        var alta = new AltaDeDocumentoFalsa();

        var resultado = await Handler(alta).Handle(
            Comando(adjunto, null, empresaId, tipoId) with { DocumentoARenovarId = elegidoId }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto);
        alta.Recibido.Should().BeNull();
        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Pendiente);
        _almacen.ArchivosGuardados.Should().Be(1);
    }

    [Fact]
    public async Task En_el_lote_el_adjunto_con_dos_Documentos_vigentes_se_queda_pendiente_y_el_resto_se_asigna()
    {
        var (empresaId, tipoAmbiguoId, tipoLibreId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Vigente(empresaId, tipoAmbiguoId, deTrabajador: false, emitidoHaceDias: 200);
        Vigente(empresaId, tipoAmbiguoId, deTrabajador: false, emitidoHaceDias: 100);
        var ambiguo = await SembrarConArchivo();
        ambiguo.FijarDestino(null, empresaId, tipoAmbiguoId);
        var libre = await SembrarConArchivo();
        libre.FijarDestino(null, empresaId, tipoLibreId);
        var mediador = new MediadorDelLote { Alta = comando => Handler(new AltaDeDocumentoFalsa()).Handle(comando, CancellationToken.None) };

        var resultado = await Lote(Total(), mediador).Handle(new AsignarAdjuntosLoteCommand(_conversacion.Id,
        [
            new AdjuntoAAsignar(ambiguo.Id, tipoAmbiguoId, null, empresaId, new DateOnly(2026, 10, 1), null, false),
            new AdjuntoAAsignar(libre.Id, tipoLibreId, null, empresaId, new DateOnly(2026, 10, 1), null, false),
        ]), CancellationToken.None);

        var delAmbiguo = resultado.Valor.Single(r => r.AdjuntoId == ambiguo.Id);
        delAmbiguo.Estado.Should().Be(EstadoAsignacionAdjunto.NoAsignado);
        delAmbiguo.Detalle.Should().Contain("varios documentos vigentes");
        delAmbiguo.FaltaElegirDocumento.Should().BeTrue();
        resultado.Valor.Single(r => r.AdjuntoId == libre.Id).FaltaElegirDocumento.Should().BeFalse();
        ambiguo.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Pendiente);
        resultado.Valor.Single(r => r.AdjuntoId == libre.Id).Estado.Should().Be(EstadoAsignacionAdjunto.Asignado);
    }

    [Fact]
    public async Task Las_opciones_a_renovar_son_solo_los_vigentes_de_ese_titular_y_tipo_con_el_mas_reciente_primero()
    {
        var adjunto = Sembrar();
        var (empresaId, tipoId) = (Guid.NewGuid(), Guid.NewGuid());
        var antiguo = Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 200);
        var reciente = Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 100);
        Vencido(empresaId, tipoId, emitidoHaceDias: 50);
        Sustituido(empresaId, tipoId);
        Vigente(Guid.NewGuid(), tipoId, deTrabajador: false, emitidoHaceDias: 10);
        Vigente(empresaId, Guid.NewGuid(), deTrabajador: false, emitidoHaceDias: 10);

        var opciones = await Opciones(Total()).Handle(
            new ObtenerDocumentosARenovarDesdeAdjuntoQuery(adjunto.Id, tipoId, null, empresaId), CancellationToken.None);

        opciones.Select(o => o.Id).Should().Equal(reciente.Id, antiguo.Id);
    }

    /// <summary>El primer caso es el control: con todo al alcance sí hay opciones, así que cada vacío se debe a lo que cambia.</summary>
    [Theory]
    [InlineData("todo al alcance", 2)]
    [InlineData("Empresa fuera de cartera", 0)]
    [InlineData("conversación fuera de cartera", 0)]
    [InlineData("rol sin Comunicaciones", 0)]
    [InlineData("adjunto inexistente", 0)]
    [InlineData("adjunto ya resuelto", 0)]
    [InlineData("sin destino", 0)]
    [InlineData("dos destinos", 0)]
    public async Task Las_opciones_a_renovar_exigen_el_adjunto_y_el_destino_al_alcance(string caso, int esperadas)
    {
        var adjunto = Sembrar();
        var (empresaId, trabajadorId, tipoId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 200);
        Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 100);
        if (caso == "adjunto ya resuelto") adjunto.Descartar(Guid.NewGuid(), DateTime.UtcNow);
        Guid[] empresas = caso switch
        {
            "Empresa fuera de cartera" => [_empresaConversacionId],
            "conversación fuera de cartera" => [empresaId],
            _ => [_empresaConversacionId, empresaId]
        };
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [trabajadorId], empresaIdsVisibles: empresas);

        var opciones = await Opciones(alcance, caso == "rol sin Comunicaciones" ? "Cliente" : "GestorCae").Handle(
            new ObtenerDocumentosARenovarDesdeAdjuntoQuery(
                caso == "adjunto inexistente" ? Guid.NewGuid() : adjunto.Id, tipoId,
                caso == "dos destinos" ? trabajadorId : null, caso == "sin destino" ? null : empresaId), CancellationToken.None);

        opciones.Should().HaveCount(esperadas);
    }

    private ObtenerDocumentosARenovarDesdeAdjuntoQueryHandler Opciones(AlcanceDatosServiceFalso alcance, string rol = "GestorCae") =>
        new(_contexto, alcance, new CurrentUserServiceFalso(Guid.NewGuid(), rol), _documentos);

    private Documento Sustituido(Guid empresaId, Guid tipoId)
    {
        var documento = Vigente(empresaId, tipoId, deTrabajador: false, emitidoHaceDias: 150);
        documento.SustituirPor(Documento.DeEmpresa(empresaId, tipoId, documento.FechaEmision, VigenciaDocumento.NoCaduca, "nuevo", null),
            MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        return documento;
    }

    private Documento Vigente(Guid titularId, Guid tipoId, bool deTrabajador, int emitidoHaceDias)
    {
        var hoy = DiaDeNegocio.Hoy();
        return Anadir(titularId, tipoId, deTrabajador, hoy.AddDays(-emitidoHaceDias), VigenciaDocumento.VenceEl(hoy.AddDays(100)));
    }

    private Documento Vencido(Guid empresaId, Guid tipoId, int emitidoHaceDias)
    {
        var hoy = DiaDeNegocio.Hoy();
        return Anadir(empresaId, tipoId, deTrabajador: false, hoy.AddDays(-emitidoHaceDias), VigenciaDocumento.VenceEl(hoy.AddDays(-1)));
    }

    private Documento Anadir(Guid titularId, Guid tipoId, bool deTrabajador, DateOnly emision, VigenciaDocumento vigencia)
    {
        var documento = deTrabajador
            ? Documento.DeTrabajador(titularId, tipoId, emision, vigencia, "archivo", null)
            : Documento.DeEmpresa(titularId, tipoId, emision, vigencia, "archivo", null);
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    [Fact]
    public async Task En_el_alta_suelta_lo_que_elige_la_persona_sustituye_a_la_propuesta()
    {
        var adjunto = await SembrarConArchivo();
        adjunto.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var empresaId = Guid.NewGuid();
        var tipoId = Guid.NewGuid();

        await Handler(new AltaDeDocumentoFalsa()).Handle(Comando(adjunto, null, empresaId, tipoId), CancellationToken.None);

        adjunto.EstadoReparto.Should().Be(EstadoRepartoAdjunto.Asignado);
        adjunto.DestinoTrabajadorId.Should().BeNull();
        adjunto.DestinoEmpresaId.Should().Be(empresaId);
        adjunto.TipoDocumentoPropuestoId.Should().Be(tipoId);
    }

    [Fact]
    public async Task Si_el_token_del_adjunto_cambio_el_alta_suelta_es_un_conflicto_y_borra_la_copia()
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa
        {
            Fallo = Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona lo cambió.")
        };

        var resultado = await Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto);
        _repositorio.Olvidados.Should().ContainSingle().Which.Should().BeSameAs(adjunto);
        _almacen.ArchivosGuardados.Should().Be(1, "solo queda el archivo del adjunto");
    }

    [Fact]
    public async Task Un_rechazo_del_alta_conserva_su_error_y_tampoco_deja_nada()
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa { Fallo = Error.Crear("Documento.TipoDocumentoArchivado", "Tipo archivado.") };

        var resultado = await Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.TipoDocumentoArchivado");
        _repositorio.Olvidados.Should().ContainSingle();
        _almacen.ArchivosGuardados.Should().Be(1);
    }

    [Theory]
    [InlineData("trabajador")]
    [InlineData("empresa")]
    [InlineData("tipo")]
    [InlineData("retirada")]
    public async Task Con_la_propuesta_cambiada_el_alta_del_lote_es_un_conflicto_antes_de_guardar_nada(string cambio)
    {
        var adjunto = await SembrarConArchivo();
        var trabajadorId = Guid.NewGuid();
        var tipoId = Guid.NewGuid();
        CambiarPropuesta(adjunto, cambio, trabajadorId, tipoId);
        var propuestaNueva = (adjunto.DestinoTrabajadorId, adjunto.DestinoEmpresaId, adjunto.TipoDocumentoPropuestoId);
        var alta = new AltaDeDocumentoFalsa();

        var resultado = await Handler(alta).Handle(
            Comando(adjunto, trabajadorId, null, tipoId) with { AplicaPropuestaFijada = true }, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoConflicto);
        alta.Recibido.Should().BeNull();
        _almacen.ArchivosGuardados.Should().Be(1, "no llega a copiar el archivo");
        adjunto.EstaPendiente.Should().BeTrue();
        (adjunto.DestinoTrabajadorId, adjunto.DestinoEmpresaId, adjunto.TipoDocumentoPropuestoId).Should().Be(propuestaNueva);
    }

    [Fact]
    public async Task Con_la_propuesta_intacta_el_alta_del_lote_asigna()
    {
        var adjunto = await SembrarConArchivo();
        var trabajadorId = Guid.NewGuid();
        var tipoId = Guid.NewGuid();
        adjunto.FijarDestino(trabajadorId, null, tipoId);

        var resultado = await Handler(new AltaDeDocumentoFalsa()).Handle(
            Comando(adjunto, trabajadorId, null, tipoId) with { AplicaPropuestaFijada = true }, CancellationToken.None);

        adjunto.DocumentoId.Should().Be(resultado.Valor);
    }

    [Fact]
    public async Task Una_excepcion_que_puede_venir_de_despues_del_commit_conserva_la_copia()
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa { Excepcion = new InvalidOperationException("Tras guardar.") };

        var accion = () => Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        await accion.Should().ThrowAsync<InvalidOperationException>();
        _repositorio.Olvidados.Should().ContainSingle();
        _almacen.ArchivosGuardados.Should().Be(2, "la copia ya puede ser el archivo del Documento");
    }

    [Fact]
    public async Task Una_validacion_o_la_falta_de_memoria_salen_antes_de_guardar_y_borran_la_copia()
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa { Excepcion = new ValidationException("Fecha no válida.") };

        var accion = () => Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        await accion.Should().ThrowAsync<ValidationException>();
        _repositorio.Olvidados.Should().ContainSingle();
        _almacen.ArchivosGuardados.Should().Be(1);
    }

    public static TheoryData<string> FallosTrasElCommit => ["excepcion-validacion", "excepcion-desconocida", "resultado-conflicto"];

    private static Exception? ExcepcionDe(string fallo) => fallo switch
    {
        "excepcion-validacion" => new ValidationException("En un evento posterior."),
        "excepcion-desconocida" => new InvalidOperationException("En un evento posterior."),
        _ => null
    };

    private static Error? ErrorDe(string fallo) =>
        fallo == "resultado-conflicto" ? Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "En un evento posterior.") : null;

    /// <summary>
    /// El adjunto guardado con el Id reservado prueba el commit, esté como esté ya el Documento: otra operación pudo
    /// eliminarlo y el filtro global lo ocultaría, y su archivo tiene que seguir ahí para poder restaurarlo.
    /// </summary>
    [Theory]
    [MemberData(nameof(FallosTrasElCommit))]
    public async Task Tras_confirmar_el_alta_se_da_por_hecha_y_la_copia_se_queda_aunque_el_Documento_ya_no_se_vea(string fallo)
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa { ConfirmaEn = _repositorio, Excepcion = ExcepcionDe(fallo), Fallo = ErrorDe(fallo) };

        var resultado = await Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        _documentos.ListaDocumentos.Should().BeEmpty();
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(adjunto.DocumentoId!.Value);
        _repositorio.Olvidados.Should().BeEmpty();
        _almacen.ArchivosGuardados.Should().Be(2, "es el archivo de un Documento confirmado");
    }

    public static TheoryData<bool, bool> LecturasRotas => new()
    {
        { true, false }, { false, false }, { true, true }, { false, true }
    };

    [Theory]
    [MemberData(nameof(LecturasRotas))]
    public async Task Si_no_se_puede_comprobar_el_alta_la_copia_se_queda_y_el_resultado_no_afirma_nada(bool conExcepcion, bool fallaLaLecturaDelAdjunto)
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa
        {
            AntesDeResponder = () =>
            {
                _repositorio.LecturaRota = fallaLaLecturaDelAdjunto;
                _documentos.LecturaRota = !fallaLaLecturaDelAdjunto;
            },
            Excepcion = conExcepcion ? new ValidationException("Fecha no válida.") : null,
            Fallo = conExcepcion ? null : Error.Crear("Alta.Rechazada", "Rechazada.")
        };

        var resultado = await Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoEstadoIndeterminado);
        _repositorio.Olvidados.Should().ContainSingle();
        _almacen.ArchivosGuardados.Should().Be(2, "en duda, la copia se conserva");
    }

    [Fact]
    public async Task Sin_poder_comprobar_el_alta_el_registro_no_revela_lo_que_traia_la_excepcion()
    {
        const string ruta = @"C:\datos\tenants\documentos\aptitud.pdf";
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa
        {
            AntesDeResponder = () => _repositorio.LecturaRota = true,
            Excepcion = new IOException($"Acceso denegado a {ruta}")
        };
        var registro = new RegistroDeAvisos<ActualizarDocumentoDesdeAdjuntoCommandHandler>();

        var resultado = await Handler(alta, registro: registro).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoEstadoIndeterminado);
        registro.Entradas.Should().Contain(e => e.Nivel == LogLevel.Error
            && e.Texto.Contains(adjunto.Id.ToString()) && e.Texto.Contains(nameof(IOException)));
        registro.Entradas.Should().NotContain(e => e.Texto.Contains(ruta) || e.Texto.Contains("Acceso denegado"));
    }

    [Fact]
    public async Task Un_conflicto_sin_comprobacion_no_dice_que_no_se_guardo_nada()
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa
        {
            AntesDeResponder = () => _documentos.LecturaRota = true,
            Fallo = Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona lo cambió.")
        };

        var resultado = await Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoEstadoIndeterminado);
        resultado.Error.Mensaje.Should().NotContain("no se ha guardado");
        _almacen.ArchivosGuardados.Should().Be(2);
    }

    /// <summary>
    /// Hay fila con el Id reservado y el adjunto no la respalda: puede ser una colisión o una eliminada, y ninguna de las
    /// dos prueba esta alta ni deja borrar el archivo.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_fila_con_el_Id_reservado_que_el_adjunto_no_respalda_no_es_exito_ni_borra_la_copia(bool eliminada)
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa
        {
            DejaFilaEn = _documentos,
            TenantDeLaFila = _tenant,
            FilaEliminada = eliminada,
            Fallo = Error.Crear("Alta.Rechazada", "Rechazada.")
        };

        var resultado = await Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue("un rechazo previo no se convierte en éxito porque exista el Id");
        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoEstadoIndeterminado);
        _repositorio.Olvidados.Should().ContainSingle();
        _almacen.ArchivosGuardados.Should().Be(2);
    }

    /// <summary>La lectura sin filtro global queda acotada al Tenant actual en la propia consulta.</summary>
    [Fact]
    public async Task Una_fila_de_otro_Tenant_no_cuenta_al_comprobar_el_alta()
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa
        {
            DejaFilaEn = _documentos,
            TenantDeLaFila = Guid.NewGuid(),
            Fallo = Error.Crear("Alta.Rechazada", "Rechazada.")
        };

        var resultado = await Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Alta.Rechazada");
        _almacen.ArchivosGuardados.Should().Be(1);
    }

    [Fact]
    public async Task Sin_Tenant_actual_el_alta_no_se_puede_comprobar_y_la_copia_se_queda()
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa { Fallo = Error.Crear("Alta.Rechazada", "Rechazada.") };

        var resultado = await Handler(alta, tenantId: null, sinTenant: true)
            .Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ActualizarDocumentoDesdeAdjuntoCommandHandler.CodigoEstadoIndeterminado);
        _almacen.ArchivosGuardados.Should().Be(2);
    }

    [Fact]
    public async Task Una_cancelacion_durante_el_alta_conserva_la_copia_y_olvida_el_cambio()
    {
        var adjunto = await SembrarConArchivo();
        var alta = new AltaDeDocumentoFalsa { Excepcion = new OperationCanceledException() };

        var accion = () => Handler(alta).Handle(Comando(adjunto, Guid.NewGuid(), null, Guid.NewGuid()), CancellationToken.None);

        await accion.Should().ThrowAsync<OperationCanceledException>();
        _repositorio.Olvidados.Should().ContainSingle();
        _almacen.ArchivosGuardados.Should().Be(2);
    }

    [Fact]
    public async Task En_el_lote_un_alta_que_no_se_pudo_comprobar_sale_en_su_fila_y_el_resto_sigue()
    {
        var enDuda = await SembrarConArchivo();
        enDuda.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var siguiente = await SembrarConArchivo();
        siguiente.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var dudosa = new AltaDeDocumentoFalsa
        {
            AntesDeResponder = () => _repositorio.LecturaRota = true,
            Fallo = Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona lo cambió.")
        };
        var mediador = new MediadorDelLote
        {
            Alta = comando => Handler(comando.AdjuntoId == enDuda.Id ? dudosa : new AltaDeDocumentoFalsa()).Handle(comando, CancellationToken.None)
        };

        var resultado = await Lote(Total(), mediador).Handle(
            new AsignarAdjuntosLoteCommand(_conversacion.Id, [Item(enDuda), Item(siguiente)]), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoAsignacionAdjunto.Indeterminado, EstadoAsignacionAdjunto.Asignado);
        resultado.Valor[0].DocumentoId.Should().BeNull();
        resultado.Valor[0].Detalle.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task En_el_lote_un_conflicto_por_token_sale_en_su_fila_sin_Documento_y_el_resto_sigue()
    {
        var enConflicto = await SembrarConArchivo();
        enConflicto.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var siguiente = await SembrarConArchivo();
        siguiente.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var conflicto = new AltaDeDocumentoFalsa { Fallo = Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona lo cambió.") };
        var mediador = new MediadorDelLote
        {
            Alta = comando => Handler(comando.AdjuntoId == enConflicto.Id ? conflicto : new AltaDeDocumentoFalsa()).Handle(comando, CancellationToken.None)
        };

        var resultado = await Lote(Total(), mediador).Handle(
            new AsignarAdjuntosLoteCommand(_conversacion.Id, [Item(enConflicto), Item(siguiente)]), CancellationToken.None);

        resultado.Valor.Select(r => r.Estado).Should().Equal(EstadoAsignacionAdjunto.Conflicto, EstadoAsignacionAdjunto.Asignado);
        resultado.Valor[0].DocumentoId.Should().BeNull();
        resultado.Valor[0].Detalle.Should().NotBeNullOrWhiteSpace();
        resultado.Valor[1].DocumentoId.Should().Be(siguiente.DocumentoId);
    }

    [Fact]
    public async Task En_el_lote_una_propuesta_cambiada_tras_leerla_sale_en_conflicto_y_sin_alta()
    {
        var adjunto = await SembrarConArchivo();
        adjunto.FijarDestino(Guid.NewGuid(), null, Guid.NewGuid());
        var trabajadorNuevo = Guid.NewGuid();
        var alta = new AltaDeDocumentoFalsa();
        var mediador = new MediadorDelLote
        {
            Alta = comando =>
            {
                adjunto.FijarDestino(trabajadorNuevo, null, comando.TipoDocumentoId);
                return Handler(alta).Handle(comando, CancellationToken.None);
            }
        };

        var resultado = await Lote(Total(), mediador).Handle(new AsignarAdjuntosLoteCommand(_conversacion.Id, [Item(adjunto)]), CancellationToken.None);

        var fila = resultado.Valor.Should().ContainSingle().Subject;
        fila.Estado.Should().Be(EstadoAsignacionAdjunto.Conflicto);
        fila.DocumentoId.Should().BeNull();
        alta.Recibido.Should().BeNull();
        adjunto.EstaPendiente.Should().BeTrue();
        adjunto.DestinoTrabajadorId.Should().Be(trabajadorNuevo);
    }

    [Fact]
    public async Task Cada_Asignacion_de_Cartera_solo_recibe_los_Ids_de_lo_que_alcanza()
    {
        var trabajadorDeA = Guid.NewGuid();
        var empresaDeB = Guid.NewGuid();
        var tipoId = Guid.NewGuid();
        var documentoDeA = Documento.DeTrabajador(trabajadorDeA, tipoId, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 1, 1)), "a", null);
        var documentoDeB = Documento.DeEmpresa(empresaDeB, tipoId, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 1, 1)), "b", null);
        _documentos.ListaDocumentos.AddRange([documentoDeA, documentoDeB]);
        var hechoPorA = Sembrar();
        hechoPorA.FijarDestino(trabajadorDeA, null, tipoId);
        hechoPorA.MarcarAsignado(documentoDeA.Id, null, DateTime.UtcNow);
        var hechoPorB = Sembrar();
        hechoPorB.FijarDestino(null, empresaDeB, tipoId);
        hechoPorB.MarcarAsignado(documentoDeB.Id, null, DateTime.UtcNow);
        var carteraA = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [trabajadorDeA], empresaIdsVisibles: [_empresaConversacionId]);
        var carteraB = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [], empresaIdsVisibles: [_empresaConversacionId, empresaDeB]);

        var vistaDeA = await Consulta(carteraA).Handle(new ObtenerRepartoAdjuntosQuery(_conversacion.Id), CancellationToken.None);
        var vistaDeB = await Consulta(carteraB).Handle(new ObtenerRepartoAdjuntosQuery(_conversacion.Id), CancellationToken.None);

        var aSobreLoSuyo = vistaDeA.Single(f => f.Id == hechoPorA.Id);
        aSobreLoSuyo.DestinoTrabajadorId.Should().Be(trabajadorDeA);
        aSobreLoSuyo.DocumentoId.Should().Be(documentoDeA.Id);
        var aSobreLoDeB = vistaDeA.Single(f => f.Id == hechoPorB.Id);
        aSobreLoDeB.DestinoEmpresaId.Should().BeNull();
        aSobreLoDeB.DocumentoId.Should().BeNull();
        aSobreLoDeB.Estado.Should().Be(EstadoRepartoAdjunto.Asignado, "la fila es del hilo, que A sí ve");

        var bSobreLoSuyo = vistaDeB.Single(f => f.Id == hechoPorB.Id);
        bSobreLoSuyo.DestinoEmpresaId.Should().Be(empresaDeB);
        bSobreLoSuyo.DocumentoId.Should().Be(documentoDeB.Id);
        var bSobreLoDeA = vistaDeB.Single(f => f.Id == hechoPorA.Id);
        bSobreLoDeA.DestinoTrabajadorId.Should().BeNull();
        bSobreLoDeA.DocumentoId.Should().BeNull();
    }

    [Fact]
    public async Task Un_Documento_que_ya_no_existe_sale_vacio_y_con_acceso_total_el_resto_se_ve()
    {
        var existente = Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 1, 1)), "a", null);
        _documentos.ListaDocumentos.Add(existente);
        var conDocumento = Sembrar();
        conDocumento.MarcarAsignado(existente.Id, null, DateTime.UtcNow);
        var sinDocumento = Sembrar();
        sinDocumento.MarcarAsignado(Guid.NewGuid(), null, DateTime.UtcNow);

        var filas = await Consulta(Total()).Handle(new ObtenerRepartoAdjuntosQuery(_conversacion.Id), CancellationToken.None);

        filas.Single(f => f.Id == conDocumento.Id).DocumentoId.Should().Be(existente.Id);
        filas.Single(f => f.Id == sinDocumento.Id).DocumentoId.Should().BeNull();
    }

    private static void CambiarPropuesta(AdjuntoMensaje adjunto, string cambio, Guid trabajadorId, Guid tipoId)
    {
        switch (cambio)
        {
            case "trabajador": adjunto.FijarDestino(Guid.NewGuid(), null, tipoId); break;
            case "empresa": adjunto.FijarDestino(null, Guid.NewGuid(), tipoId); break;
            case "tipo": adjunto.FijarDestino(trabajadorId, null, Guid.NewGuid()); break;
            default: adjunto.FijarDestino(null, null, null); break;
        }
    }

    private async Task<AdjuntoMensaje> SembrarConArchivo() =>
        Sembrar(archivoUrl: await _almacen.GuardarAsync(new MemoryStream("%PDF-"u8.ToArray()), "aptitud.pdf"));

    private static ActualizarDocumentoDesdeAdjuntoCommand Comando(AdjuntoMensaje adjunto, Guid? trabajadorId, Guid? empresaId, Guid tipoId) =>
        new(adjunto.Id, tipoId, trabajadorId, empresaId, new DateOnly(2026, 10, 1), null, null);

    private ActualizarDocumentoDesdeAdjuntoCommandHandler Handler(
        AltaDeDocumentoFalsa alta, Guid? usuarioId = null, Guid? tenantId = null, bool sinTenant = false,
        ILogger<ActualizarDocumentoDesdeAdjuntoCommandHandler>? registro = null) => new(
        _contexto, _repositorio, Total(), _documentos, alta, alta, _almacen, new CurrentUserServiceFalso(usuarioId ?? Guid.NewGuid()),
        new TenantActualFijo(sinTenant ? null : tenantId ?? _tenant), registro ?? NullLogger<ActualizarDocumentoDesdeAdjuntoCommandHandler>.Instance);

    /// <summary>Permite que la lectura de Documentos falle a partir de un momento: el alta sigue su curso antes de eso.</summary>
    private sealed class DocumentosConLecturaRompible : DocumentosQueryContextFalso, IDocumentosQueryContext
    {
        public bool LecturaRota { get; set; }

        IQueryable<Documento> IDocumentosQueryContext.Documentos =>
            LecturaRota ? throw new InvalidOperationException("Sin conexión.") : Documentos;
    }

    internal sealed class AdjuntoRepositorioFalso(ComunicacionesQueryContextFalso contexto) : IAdjuntoMensajeRepository
    {
        public Task<AdjuntoMensaje?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(contexto.ListaAdjuntosMensaje.FirstOrDefault(a => a.Id == id));

        /// <summary>Lo que hay en la base: el adjunto del contexto falso lleva la transición aunque no se haya guardado.</summary>
        public Guid? DocumentoGuardadoId { get; set; }
        public bool LecturaRota { get; set; }

        public Task<Guid?> ObtenerDocumentoGuardadoIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            LecturaRota ? throw new InvalidOperationException("Sin conexión.") : Task.FromResult(DocumentoGuardadoId);

        public List<AdjuntoMensaje> Olvidados { get; } = [];
        public void OlvidarCambios(AdjuntoMensaje adjunto) => Olvidados.Add(adjunto);
    }

    /// <summary>
    /// Hace de Crear/RenovarDocumento: recoge el comando y mira el adjunto en el instante del guardado, sin Documento real.
    /// </summary>
    private sealed class AltaDeDocumentoFalsa : IMediator
    {
        public object? Recibido { get; private set; }
        public Error? Fallo { get; init; }
        public Exception? Excepcion { get; init; }
        public AdjuntoMensaje? Adjunto { get; init; }
        public bool AdjuntoAsignadoAlGuardar { get; private set; }

        /// <summary>Si se indica, el adjunto queda guardado con el Id reservado antes de responder: lo que siga es posterior al commit.</summary>
        public AdjuntoRepositorioFalso? ConfirmaEn { get; init; }

        /// <summary>Si se indica, hay una fila con el Id reservado sin que nada la relacione con esta alta.</summary>
        public DocumentosQueryContextFalso? DejaFilaEn { get; init; }
        public Guid TenantDeLaFila { get; init; }
        public bool FilaEliminada { get; init; }

        public Action? AntesDeResponder { get; init; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibido = request;
            AdjuntoAsignadoAlGuardar = Adjunto is { EstadoReparto: EstadoRepartoAdjunto.Asignado };

            var reservado = request switch
            {
                CrearDocumentoCommand crear => crear.DocumentoIdReservado,
                RenovarDocumentoCommand renovar => renovar.DocumentoIdReservado,
                _ => throw new NotSupportedException(request.GetType().Name)
            };
            if (ConfirmaEn is not null) ConfirmaEn.DocumentoGuardadoId = reservado;
            if (DejaFilaEn is not null)
            {
                var fila = Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 10, 1),
                    VigenciaDocumento.VenceEl(new DateOnly(2027, 10, 1)), "copia", null, reservado);
                typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(fila, TenantDeLaFila);
                if (FilaEliminada) fila.MarcarComoEliminado(Guid.NewGuid());
                DejaFilaEn.ListaDocumentos.Add(fila);
            }

            AntesDeResponder?.Invoke();

            if (Excepcion is not null) throw Excepcion;
            if (Fallo is not null) return Task.FromResult((TResponse)(object)Result.Fallo<Guid>(Fallo));

            return Task.FromResult((TResponse)(object)Result.Exito(reservado!.Value));
        }

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    internal sealed class TiposDocumentoVacio : ITiposDocumentoQueryContext
    {
        public IQueryable<TipoDocumento> TiposDocumento => Vacia<TipoDocumento>();
        public IQueryable<TipoDocumentoCentro> TiposDocumentoCentros => Vacia<TipoDocumentoCentro>();
        public IQueryable<TipoDocumentoAlias> TiposDocumentoAlias => Vacia<TipoDocumentoAlias>();
        public IQueryable<ConfiguracionIaDocumentoCliente> ConfiguracionesIaDocumentoCliente => Vacia<ConfiguracionIaDocumentoCliente>();
        public IQueryable<ToleranciaDocumentoClienteEmpresarial> ToleranciasDocumentoClienteEmpresarial => Vacia<ToleranciaDocumentoClienteEmpresarial>();

        private static IQueryable<T> Vacia<T>() => new TestAsyncQueryable<T>(new List<T>().AsQueryable());
    }

    private sealed class MediadorDelLote : IMediator
    {
        public List<ActualizarDocumentoDesdeAdjuntoCommand> Enviados { get; } = [];
        public List<object> OtrasPeticiones { get; } = [];
        public Guid? RechazarAdjuntoId { get; init; }
        public Dictionary<Guid, Exception> ExcepcionPorAdjunto { get; } = [];

        /// <summary>Sustituye a la respuesta por defecto: el handler real del alta, o lo que pase durante ella.</summary>
        public Func<ActualizarDocumentoDesdeAdjuntoCommand, Task<Result<Guid>>>? Alta { get; init; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is not ActualizarDocumentoDesdeAdjuntoCommand comando)
            {
                OtrasPeticiones.Add(request);
                throw new NotSupportedException(request.GetType().Name);
            }

            Enviados.Add(comando);
            if (ExcepcionPorAdjunto.TryGetValue(comando.AdjuntoId, out var excepcion)) throw excepcion;

            if (Alta is not null) return (TResponse)(object)await Alta(comando);

            var resultado = comando.AdjuntoId == RechazarAdjuntoId
                ? Result.Fallo<Guid>(Error.Crear("Alta.Rechazada", "Sin hueco en el alta."))
                : Result.Exito(Guid.NewGuid());
            return (TResponse)(object)resultado;
        }

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
