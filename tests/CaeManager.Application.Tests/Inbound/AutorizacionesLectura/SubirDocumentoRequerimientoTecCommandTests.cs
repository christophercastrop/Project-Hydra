using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.Senales;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Tests.BandejaSalida;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

/// <summary>
/// La subida del Tenant TEC a un requerimiento (demo Inbound, P2): la clave (contrato de acceso, tipo de documento del Tenant
/// TCE, sujeto) se revalida contra la lectura inversa X-2 y contra
/// los sujetos que asigna <see cref="ObtenerRequerimientosTecQuery"/> (la real, con los mismos datos), el tipo propio sale
/// del catálogo por el nombre y el documento se crea o se renueva con los comandos de siempre, que aquí solo se
/// anotan. Que X-2 solo dé contratos del Tenant TEC del contexto firmado lo mide la integración (solo en CI).
/// </summary>
public class SubirDocumentoRequerimientoTecCommandTests
{
    private const string Administrador = "Administrador";

    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly Guid _tenantTce = Guid.NewGuid();
    private readonly Guid _centro = Guid.NewGuid();
    private readonly AsignacionesContratoQueryContextFalso _asignaciones = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly ConfiguracionQueryContextFalso _configuracion = new();
    private readonly List<RequisitoTecDto> _requisitos = [];

    private readonly Empresa _propia = new("Montajes Moncayo S.L.");
    private readonly Trabajador _asignado;
    private readonly Trabajador _noAsignado;
    private readonly TipoDocumento _formacion = new("Formación en altura", null, false, 1, AmbitoAplicacion.Trabajador,
        sensibilidad: SensibilidadDocumental.DatosPersonales);
    private readonly TipoDocumento _seguro = new("Seguro de responsabilidad civil", null, false, 2, AmbitoAplicacion.Empresa,
        sensibilidad: SensibilidadDocumental.SinDatosPersonales);

    public SubirDocumentoRequerimientoTecCommandTests()
    {
        _asignado = Trabajador.DeEmpresa(_propia.Id, "Luis", "Gómez Ara", "12345678Z");
        _noAsignado = Trabajador.DeEmpresa(_propia.Id, "Ana", "Pérez", "00000000T");
        _empresas.ListaEmpresas.Add(_propia);
        _trabajadores.ListaTrabajadores.AddRange([_asignado, _noAsignado]);
        _tipos.ListaTiposDocumento.AddRange([_formacion, _seguro]);
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
    }

    private sealed class PuertaQueNiega : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    /// <summary>Resuelve la Query con su handler real y anota los comandos de Documentos sin ejecutarlos.</summary>
    private sealed class MediadorDePrueba(ObtenerRequerimientosTecQueryHandler consulta) : IMediator
    {
        public Guid IdDevuelto { get; private set; }
        public List<Guid> Publicados { get; } = [];
        public Action? AlPublicar { get; set; }
        public Action? AntesDeConsultar { get; set; }

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Publish((object)notification, cancellationToken);

        public Task Publish(object notification, CancellationToken cancellationToken = default)
        {
            AlPublicar?.Invoke();
            Publicados.Add(((DocumentacionCambiadaEvent)notification).DocumentoId);
            return Task.CompletedTask;
        }

        /// <summary>El comando de Documentos responde un fallo (alcance, firma del archivo, concurrencia…).</summary>
        public bool ComandoFalla { get; set; }

        public List<object> Enviados { get; } = [];

        /// <summary>El encargo de administración ya no es pleno: el pipeline interrumpe la consulta.</summary>
        public bool ConsultaExcluida { get; set; }

        /// <summary>Se ejecuta al enviar un comando de Documentos, ya anotado: simula lo que ocurre durante la subida.</summary>
        public Action? AlEnviarComando { get; set; }

        /// <summary>El handler que ejecuta de verdad la renovación, con su bloqueo y su segundo cotejo.</summary>
        public Func<RenovarDocumentoCommand, CancellationToken, Task<Result<Guid>>>? AlRenovar { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (request is ObtenerRequerimientosTecQuery query)
            {
                AntesDeConsultar?.Invoke();
                return ConsultaExcluida
                    ? throw new ActoExcluidoDelEncargoException(nameof(ObtenerRequerimientosTecQuery))
                    : (TResponse)(object)await consulta.Handle(query, cancellationToken);
            }

            Enviados.Add(request);
            AlEnviarComando?.Invoke();
            if (AlRenovar is not null && request is RenovarDocumentoCommand renovacion)
                return (TResponse)(object)await AlRenovar(renovacion, cancellationToken);
            IdDevuelto = request switch
            {
                CrearDocumentoCommand { DocumentoIdReservado: { } id } => id,
                RenovarDocumentoCommand { DocumentoIdReservado: { } id } => id,
                _ => throw new NotSupportedException($"Petición sin Id reservado: {request.GetType().Name}.")
            };
            return (TResponse)(object)(ComandoFalla
                ? Result.Fallo<Guid>(Error.Crear("Documento.ArchivoNoValido", "El archivo no es válido."))
                : Result.Exito(IdDevuelto));
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private RequisitoTecDto Requisito(
        string tipo, string entidad = "Trabajador", Guid? contrato = null, string ambito = "GeneralTec", int tiposContratacion = 7)
    {
        var requisito = new RequisitoTecDto(contrato ?? _contrato, "Logística Delta Sur", _centro, "Planta Zaragoza Norte",
            "Logística Delta Sur S.A.", Guid.NewGuid(), Guid.NewGuid(), tipo, entidad, "Certificado vigente", "Fija", 12, 0, true, ambito,
            "DeCentro", "Todos", tiposContratacion);
        _requisitos.Add(requisito);
        return requisito;
    }

    /// <summary>Asigna Trabajadores a un contrato de acceso y a su Centro (C4, B-09b), como AsignarTrabajadorContratoAccesoCommand.</summary>
    private void Asignar(params Trabajador[] trabajadores) => AsignarA(_contrato, trabajadores);

    private void AsignarA(Guid contrato, params Trabajador[] trabajadores)
    {
        foreach (var t in trabajadores)
            _asignaciones.Asignaciones.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _tenantTce, contrato, _centro, t.Id, Guid.NewGuid(), DateTime.UtcNow));
    }

    /// <summary>El Administrador con un papel activo dado (por ejemplo, el del Operador CAE externo que opera en Outbound).</summary>
    private sealed class UsuarioConPapel(PapelActivo papel) : ICurrentUserService
    {
        private readonly Guid _id = Guid.NewGuid();

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(_id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Administrador);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(Administrador);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private (SubirDocumentoRequerimientoTecCommandHandler Handler, MediadorDePrueba Mediador, LectorRequerimientosTecFalso Lector) Montar(
        IAutorizacionInbound? puerta = null, string? rol = Administrador, ICurrentUserService? usuarioActual = null,
        ILogger<SubirDocumentoRequerimientoTecCommandHandler>? registro = null, ReferenciasCorreccionTec? referencias = null)
    {
        var lector = new LectorRequerimientosTecFalso(_requisitos, _tenantTce) { ParaOtro = _paraOtro };
        var usuario = usuarioActual ?? new CurrentUserServiceFalso(Guid.NewGuid(), rol);
        var consulta = new ObtenerRequerimientosTecQueryHandler(
            lector, _asignaciones, _trabajadores, _empresas, _tipos, _documentos,
            _configuracion, usuario, puerta ?? new AutorizacionInboundQuePermite(),
            _veredictosCorreccion ?? new LectorVeredictosTecFalso(), referencias, _equivalencias);
        var mediador = new MediadorDePrueba(consulta);
        var handler = new SubirDocumentoRequerimientoTecCommandHandler(
            puerta ?? new AutorizacionInboundQuePermite(), usuario, lector, _tipos, _documentos, _bloqueo, mediador,
            new BandejaSalidaFalsa(), _senalizador,
            registro ?? NullLogger<SubirDocumentoRequerimientoTecCommandHandler>.Instance, referencias);
        return (handler, mediador, lector);
    }

    private readonly BloqueoDeAsignacionFalso _bloqueo = new();

    /// <summary>
    /// Anota qué pareja se bloquea y si la operación está dentro. <see cref="MientrasEspera"/> es lo que otra transacción
    /// confirma mientras la subida espera el bloqueo (la retirada o el rechazo que llegan antes): con el bloqueo real, la
    /// operación lo ve porque todas sus lecturas son posteriores a la espera.
    /// </summary>
    private sealed class BloqueoDeAsignacionFalso : IBloqueoAsignacionTrabajadorContrato
    {
        public List<(Guid Contrato, Guid Trabajador)> Bloqueadas { get; } = [];

        public bool Dentro { get; private set; }

        public Action? MientrasEspera { get; set; }
        public Action? EntreIntentos { get; set; }

        /// <summary>El COMMIT falla después de que la operación escribiera.</summary>
        public Exception? FalloAlConfirmar { get; set; }

        public int LecturasReservadas { get; private set; }

        public List<(Guid Sujeto, Guid Tipo)> Originales { get; } = [];

        /// <summary>Lo que otra subida del mismo original confirma mientras esta espera.</summary>
        public Action? MientrasEsperaElOriginal { get; set; }

        public Task SerializarOriginalAsync(Guid sujetoId, Guid tipoDocumentoId, CancellationToken cancellationToken = default)
        {
            Dentro.Should().BeTrue();
            Originales.Add((sujetoId, tipoDocumentoId));
            MientrasEsperaElOriginal?.Invoke();
            return Task.CompletedTask;
        }

        public Task<Result> EjecutarConAsignacionBloqueadaAsync(
            Guid contratoAccesoId, Guid trabajadorId, Func<CancellationToken, Task<Result>> operacion,
            CancellationToken cancellationToken = default)
        {
            Bloqueadas.Add((contratoAccesoId, trabajadorId));
            return EjecutarAsync(operacion, cancellationToken);
        }

        public Task<Result> EjecutarConLecturaReservadaAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            LecturasReservadas++;
            return EjecutarAsync(operacion, cancellationToken);
        }

        private async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken)
        {
            MientrasEspera?.Invoke();
            Dentro = true;
            try
            {
                var resultado = Result.Exito();
                try
                {
                    resultado = await operacion(cancellationToken);
                }
                catch (FalloTransitorio) when (EntreIntentos is not null)
                {
                    // Como la estrategia de ejecución: el primer intento se pierde y la operación se repite.
                }
                if (EntreIntentos is { } preparar)
                {
                    preparar();
                    resultado = await operacion(cancellationToken);
                }
                return FalloAlConfirmar is { } fallo ? throw fallo : resultado;
            }
            finally
            {
                Dentro = false;
            }
        }
    }

    private const string CorreoPersonal = "persona@ejemplo.test";
    private readonly SenalizadorFalso _senalizador = new();

    private sealed class FalloTransitorio() : DbException(CorreoPersonal)
    {
        public override bool IsTransient => true;
    }

    /// <summary>Anota cada intento y devuelve los fallos previstos en orden.</summary>
    private sealed class SenalizadorFalso : ISenalizadorInbound
    {
        public Queue<Exception> Fallos { get; } = new();

        public List<Guid> Senaladas { get; } = [];

        /// <summary>El token con el que se pidió cada señal, para comprobar que no es el de la petición.</summary>
        public List<CancellationToken> Tokens { get; } = [];

        public Action? AlSenalar { get; set; }

        public Task RecuperarSenalAsync(Guid eventoId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Solo el despachador recupera señales.");

        public Task SenalarDocumentoSubidoAsync(Guid documentoId, CancellationToken cancellationToken = default)
        {
            AlSenalar?.Invoke();
            Senaladas.Add(documentoId);
            Tokens.Add(cancellationToken);
            return Fallos.TryDequeue(out var fallo) ? Task.FromException(fallo) : Task.CompletedTask;
        }

        // Anota en vez de lanzar: el handler se traga las excepciones de la señal, así que lanzar no se vería.
        public List<Guid> PerfilesSenalados { get; } = [];

        public Task SenalarPerfilTrabajadorCambiadoAsync(Guid trabajadorId, CancellationToken cancellationToken = default)
        {
            PerfilesSenalados.Add(trabajadorId);
            return Task.CompletedTask;
        }
    }

    private SubirDocumentoRequerimientoTecCommand Subida(
        RequisitoTecDto requisito, Guid sujetoId, SujetoRequerimientoTec sujeto = SujetoRequerimientoTec.Trabajador) =>
        new(requisito.ContratoAccesoId, requisito.TipoDocumentoId, sujeto, sujetoId, _hoy.AddDays(-1), _hoy.AddMonths(12),
            "clave-del-pdf", "Curso de 2026");

    /// <summary>Lo que envía la pantalla: la referencia de la fila que enseña o, si no hay original vigente, que esperaba un alta.</summary>
    private static async Task<SubirDocumentoRequerimientoTecCommand> ComoLaPantallaAsync(
        MediadorDePrueba mediador, SubirDocumentoRequerimientoTecCommand subida)
    {
        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Single(f => f.ContratoAccesoId == subida.ContratoAccesoId
            && f.TipoDocumentoId == subida.TipoDocumentoId && f.SujetoId == subida.SujetoId);
        return subida with
        {
            Corregir = fila.OriginalParaCotejo,
            DestinoVisto = fila.DestinoPropuesto,
            EsperabaAlta = fila.OriginalParaCotejo is null && fila.DocumentosVigentes == 0
        };
    }

    [Fact]
    public async Task La_subida_por_tipo_crea_un_solo_documento_que_cubre_los_dos_niveles_que_lo_piden()
    {
        // Clave por tipo (2026-12-03): dos niveles del mismo tipo del Tenant TCE son un requerimiento, y la subida se dirige
        // a él con el tipo, no con uno de los niveles.
        var centro = Requisito("Formación en altura");
        _requisitos.Add(centro with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "PorActividad" });
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(centro, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
            .Which.TipoDocumentoId.Should().Be(_formacion.Id);
    }

    [Theory]
    [InlineData(-13, false)]
    [InlineData(-11, true)]
    public async Task Con_vencimiento_automatico_una_emision_que_ya_habria_vencido_no_sustituye_al_que_espera(int meses, bool admitida)
    {
        var automatico = new TipoDocumento(_formacion.Nombre, 12, true, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Remove(_formacion);
        _tipos.ListaTiposDocumento.Add(automatico);
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var esperando = Documento.DeTrabajador(_asignado.Id, automatico.Id, _hoy.AddDays(-10),
            VigenciaDocumento.VenceEl(_hoy.AddMonths(11)), "clave-original");
        _documentos.ListaDocumentos.Add(esperando);
        var (handler, mediador, _) = Montar();
        var subida = await ComoLaPantallaAsync(mediador,
            Subida(requisito, _asignado.Id) with { FechaEmision = _hoy.AddMonths(meses), FechaVencimiento = null });

        var resultado = await handler.Handle(subida, CancellationToken.None);

        if (admitida)
        {
            resultado.EsExitoso.Should().BeTrue();
            var renovacion = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Subject;
            renovacion.Id.Should().Be(esperando.Id);
            renovacion.ErrorSiYaVencio.Should().Be(SubirDocumentoRequerimientoTecErrores.EmisionDaDocumentoVencido,
                "la renovación lo repite con el plazo que tenga el tipo al guardar");
        }
        else
        {
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.EmisionDaDocumentoVencido);
            mediador.Enviados.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(-13, false)]
    [InlineData(-11, true)]
    [InlineData(-12, true)]
    public async Task Con_vencimiento_automatico_la_primera_subida_no_admite_una_emision_que_ya_habria_vencido(int meses, bool admitida)
    {
        var automatico = new TipoDocumento(_formacion.Nombre, 12, true, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Remove(_formacion);
        _tipos.ListaTiposDocumento.Add(automatico);
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        var subida = await ComoLaPantallaAsync(mediador,
            Subida(requisito, _asignado.Id) with { FechaEmision = _hoy.AddMonths(meses), FechaVencimiento = null });

        var resultado = await handler.Handle(subida, CancellationToken.None);

        if (admitida)
        {
            resultado.EsExitoso.Should().BeTrue();
            mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
                .Which.ErrorSiYaVencio.Should().Be(SubirDocumentoRequerimientoTecErrores.EmisionDaDocumentoVencido,
                    "el alta lo repite con el plazo que tenga el tipo al guardar");
        }
        else
        {
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.EmisionDaDocumentoVencido);
            mediador.Enviados.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    public async Task Una_fecha_de_vencimiento_ya_pasada_se_rechaza_con_su_propio_motivo(int dias, bool admitida)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        var subida = await ComoLaPantallaAsync(mediador,
            Subida(requisito, _asignado.Id) with { FechaEmision = _hoy.AddMonths(-1), FechaVencimiento = _hoy.AddDays(dias) });

        var resultado = await handler.Handle(subida, CancellationToken.None);

        resultado.EsExitoso.Should().Be(admitida);
        mediador.Enviados.Should().HaveCount(admitida ? 1 : 0);
        if (!admitida)
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.VencimientoYaPasado);
    }

    [Fact]
    public async Task Si_el_centro_causa_baja_entre_lecturas_la_aceptacion_vencida_solo_se_consulta()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var aceptado = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-13),
            VigenciaDocumento.VenceEl(_hoy.AddDays(-1)), "clave-original");
        var lector = _veredictosCorreccion = new LectorVeredictosTecFalso();
        lector.Filas.Add(new VeredictoTecDto(_contrato, aceptado.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow, aceptado.FechaEmision, aceptado.FechaVencimiento, false));
        lector.Bajas[aceptado.Id] = new OriginalDeBajaTec(_formacion.Id, _asignado.Id, null, aceptado.CreadoEnUtc);
        var (handler, mediador, _) = Montar();
        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));
        subida.EsperabaAlta.Should().BeTrue();
        mediador.AntesDeConsultar = () => _requisitos[0] = requisito with { CentroEliminado = true };

        var resultado = await handler.Handle(subida, CancellationToken.None);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado);
        mediador.Enviados.Should().BeEmpty();
        mediador.Publicados.Should().BeEmpty();
        (await mediador.Send(Abrir)).Single().CentroEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_no_se_sube_aunque_el_requisito_se_siga_leyendo()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos[0] = requisito with { CentroEliminado = true };
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_tipo_que_solo_pide_otro_contrato_de_acceso_se_rechaza_sin_escribir()
    {
        Requisito("Formación en altura");
        var deOtroContrato = Requisito("Formación en altura", contrato: Guid.NewGuid());
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(
            Subida(deOtroContrato with { ContratoAccesoId = _contrato }, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_sujeto_asignado_solo_a_otro_contrato_de_acceso_se_rechaza_aunque_ese_contrato_pida_el_mismo_tipo()
    {
        var otroContrato = Guid.NewGuid();
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito with { ContratoAccesoId = otroContrato });
        var deOtro = Trabajador.DeEmpresa(_propia.Id, "Marta", "Ruiz", "11111111H");
        _trabajadores.ListaTrabajadores.Add(deOtro);
        Asignar(_asignado);
        AsignarA(otroContrato, deOtro);
        var (handler, mediador, _) = Montar();

        var cruzada = await handler.Handle(Subida(requisito, deOtro.Id), CancellationToken.None);

        cruzada.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Codigo);
        mediador.Enviados.Should().BeEmpty();
        (await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito with { ContratoAccesoId = otroContrato }, deOtro.Id)), CancellationToken.None))
            .EsExitoso.Should().BeTrue("control: en su propio contrato de acceso el mismo sujeto sí se acepta");
    }

    [Fact]
    public async Task Un_nivel_especifico_fusionado_con_uno_general_del_mismo_tipo_rechaza_la_subida()
    {
        // R-2: al fusionar gana lo más exigente; un documento general no cubre el nivel específico, así que no se sube.
        var general = Requisito("Formación en altura");
        _requisitos.Add(general with { RequisitoId = Guid.NewGuid(), AmbitoDocumento = "EspecificoCentro", CapaPlantilla = "PorRiesgo" });
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(general, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoEspecifico.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData("ExigenciasClienteEmpresarial")]
    [InlineData("ExigenciaContrato")]
    public async Task Un_nivel_especifico_que_se_ordena_despues_del_general_tambien_rechaza_la_subida(string capaDelEspecifico)
    {
        // El nivel general (DeCentro) va primero en la fusión y el específico, en una capa que se ordena al final: mirar solo el
        // primer nivel dejaría pasar una subida que no mueve el requerimiento.
        var general = Requisito("Formación en altura");
        _requisitos.Add(general with { RequisitoId = Guid.NewGuid(), AmbitoDocumento = "EspecificoTce", CapaPlantilla = capaDelEspecifico });
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var fusionado = (await mediador.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false))).Should().ContainSingle().Subject;
        fusionado.Niveles.Select(n => n.AmbitoDocumento).Should().Equal(["GeneralTec", "EspecificoTce"], "el general va primero");

        var resultado = await handler.Handle(Subida(general, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoEspecifico.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_trio_valido_sin_documento_vigente_crea_el_documento_con_el_tipo_propio_del_mismo_nombre()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(mediador.IdDevuelto);
        var alta = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>().Subject;
        alta.TrabajadorId.Should().Be(_asignado.Id);
        alta.EmpresaId.Should().BeNull();
        alta.ClienteId.Should().BeNull();
        alta.TipoDocumentoId.Should().Be(_formacion.Id);
        alta.FechaEmision.Should().Be(_hoy.AddDays(-1));
        alta.FechaVencimientoManual.Should().Be(_hoy.AddMonths(12));
        alta.ArchivoUrl.Should().Be("clave-del-pdf");
        alta.Comentarios.Should().Be("Curso de 2026");
    }

    [Fact]
    public async Task La_Empresa_propia_recibe_el_documento_de_Empresa_sin_ningun_Trabajador_asignado()
    {
        // CA-22: los documentos generales de la Empresa van siempre; ya no hay «IncluyeDocumentosEmpresa» (M1).
        var requisito = Requisito("Seguro de responsabilidad civil", entidad: "Empresa");
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _propia.Id, SujetoRequerimientoTec.Empresa)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var alta = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>().Subject;
        alta.EmpresaId.Should().Be(_propia.Id);
        alta.TrabajadorId.Should().BeNull();
        alta.TipoDocumentoId.Should().Be(_seguro.Id);
    }

    [Theory]
    [InlineData(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Confirmada)]
    public async Task Con_un_documento_vigente_propio_del_tipo_lo_renueva_con_su_version(EstadoAsignacionTrabajadorContrato estado)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _asignaciones.FijarEstado(_contrato, _asignado.Id, estado);
        var vigente = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), "clave-original");
        _documentos.ListaDocumentos.Add(vigente);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var renovacion = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Subject;
        renovacion.Id.Should().Be(vigente.Id);
        renovacion.Version.Should().Be(vigente.Version);
        renovacion.ArchivoUrl.Should().Be("clave-del-pdf");
        renovacion.FechaEmision.Should().Be(_hoy.AddDays(-1));
        renovacion.ComprobarSustitucion.Should().NotBeNull();
        var cotejar = renovacion.ComprobarSustitucion!;
        (await cotejar(default)).Should().BeNull();
        _veredictosCorreccion.Filas.Add(new VeredictoTecDto(_contrato, vigente.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow, vigente.FechaEmision, vigente.FechaVencimiento, false));
        (await cotejar(default)).Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
    }

    [Theory]
    [InlineData("solo", 1)]
    [InlineData("con otro registro posterior", 2)]
    [InlineData("con otro con archivo", 2)]
    public async Task Subir_el_archivo_sustituye_al_registro_que_no_lo_tenia(string caso, int esperado)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        Documento Nuevo(string? archivo) => Documento.DeTrabajador(
            _asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), archivo);
        _documentos.ListaDocumentos.Add(Nuevo(null));
        if (caso != "solo")
            _documentos.ListaDocumentos.Add(caso == "con otro con archivo" ? Nuevo("clave-original") : Nuevo(null));
        typeof(CaeManager.Domain.Common.EntidadBase).GetProperty(nameof(Documento.CreadoEnUtc))!
            .SetValue(_documentos.ListaDocumentos[0], DateTime.UtcNow.AddMinutes(-5));
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        var renovacion = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Subject;
        renovacion.Id.Should().Be(_documentos.ListaDocumentos[esperado - 1].Id);
        renovacion.ArchivoUrl.Should().Be("clave-del-pdf");
        (await renovacion.ComprobarSustitucion!(default)).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_la_aceptada_vencida_la_subida_sustituye_al_registro_sin_archivo_que_queda(bool sucede)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var aceptado = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-13), VigenciaDocumento.VenceEl(_hoy.AddDays(-1)), "clave-original");
        var registro = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddDays(-2), VigenciaDocumento.VenceEl(_hoy.AddMonths(11)));
        var lector = _veredictosCorreccion = new LectorVeredictosTecFalso();
        lector.Filas.Add(new VeredictoTecDto(_contrato, aceptado.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow, aceptado.FechaEmision, aceptado.FechaVencimiento, false));
        if (sucede)
        {
            aceptado.SustituirPor(registro, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            _documentos.ListaDocumentos.Add(aceptado);
        }
        else
            lector.Bajas[aceptado.Id] = new OriginalDeBajaTec(_formacion.Id, _asignado.Id, null, aceptado.CreadoEnUtc);
        _documentos.ListaDocumentos.Add(registro);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(registro.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Subsanar_el_pago_con_la_aceptacion_en_vigor_sustituye_al_registro_sin_archivo(bool sucede)
    {
        var (requisito, aceptado) = PrepararRenovarOPago(pago: true, conOtro: false);
        var registro = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddDays(-2), VigenciaDocumento.NoCaduca);
        _documentos.ListaDocumentos.Add(registro);
        if (sucede)
            aceptado.SustituirPor(registro, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        else
        {
            _documentos.ListaDocumentos.Remove(aceptado);
            _veredictosCorreccion!.Bajas[aceptado.Id] = new OriginalDeBajaTec(_formacion.Id, _asignado.Id, null, aceptado.CreadoEnUtc);
        }
        var (handler, mediador, _) = Montar();
        var fila = (await mediador.Send(Abrir)).Single();
        fila.Veredicto!.DocumentoOrigenId.Should().Be(aceptado.Id, "control: la aceptación sigue a la vista");
        (fila.DebeRenovar, fila.SubsanacionPago is not null).Should().Be((false, true), "control: en vigor y toca el pago");

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        var renovacion = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Subject;
        renovacion.Id.Should().Be(registro.Id);
        (await renovacion.ComprobarSustitucion!(default)).Should().BeNull();
    }

    [Fact]
    public async Task Una_sustitucion_que_esperaba_no_ignora_el_registro_que_aparece_mientras()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        Documento Registro() => Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca);
        _documentos.ListaDocumentos.Add(Registro());
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar();
        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));
        _bloqueo.MientrasEsperaElOriginal = () => _documentos.ListaDocumentos.Add(Registro());

        var resultado = await handler.Handle(subida, CancellationToken.None);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_pantalla_no_vio_el_registro_sin_archivo_no_crea_otro()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _documentos.ListaDocumentos.Add(Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca));
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id) with { EsperabaAlta = true }, CancellationToken.None);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();
    }

    private readonly HashSet<DocumentoParaOtroTec> _paraOtro = [];

    [Fact]
    public async Task Lo_que_se_hizo_para_otro_se_conserva_y_la_subida_da_de_alta_el_de_este_contrato()
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var deOtro = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(deOtro);
        _paraOtro.Add(new(_contrato, deOtro.Id));
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(
            await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>();
    }

    [Fact]
    public async Task Un_documento_que_la_lectura_no_vio_detiene_la_subida_aunque_haya_otro_hecho_para_otro()
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var deOtro = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(deOtro);
        _paraOtro.Add(new(_contrato, deOtro.Id));
        var (handler, mediador, _) = Montar();
        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));
        _bloqueo.MientrasEsperaElOriginal = () => _documentos.ListaDocumentos.Add(
            Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-nueva"));

        var resultado = await handler.Handle(subida, CancellationToken.None);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();
    }

    private LectorVeredictosTecFalso? _veredictosCorreccion;
    private EquivalenciasRequerimientosTec? _equivalencias;

    private readonly TipoDocumento _curso = new("Curso de trabajos en altura", null, false, 3, AmbitoAplicacion.Trabajador,
        sensibilidad: SensibilidadDocumental.DatosPersonales);

    /// <summary>Se pide un curso y lo cubre la formación en altura, que ese Tenant TCE declara equivalente.</summary>
    private (RequisitoTecDto Requisito, Documento Equivalente) CubiertoPorEquivalente()
    {
        var requisito = Requisito(_curso.Nombre);
        _requisitos[0] = requisito with { TiposEquivalentesNombres = [_formacion.Nombre] };
        Asignar(_asignado);
        var documento = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(documento);
        _equivalencias = new(true);
        _veredictosCorreccion = new LectorVeredictosTecFalso { DevuelveCoberturaPorEquivalencia = true };
        return (requisito, documento);
    }

    [Fact]
    public async Task Actualizar_el_equivalente_renueva_ese_documento_aunque_el_catalogo_no_tenga_el_tipo_pedido()
    {
        var (requisito, equivalente) = CubiertoPorEquivalente();
        var (handler, mediador, _) = Montar();
        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Single();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id) with
        {
            TipoEquivalenteNombre = fila.TipoQueCubreNombre,
            Corregir = fila.OriginalParaCotejo,
        }, default);

        resultado.EsExitoso.Should().BeTrue();
        var renovacion = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Subject;
        renovacion.Id.Should().Be(equivalente.Id);
        (await renovacion.ComprobarSustitucion!(default)).Should().BeNull();
        _veredictosCorreccion!.Filas.Add(new VeredictoTecDto(_contrato, equivalente.Id, Guid.NewGuid(),
            EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow, equivalente.FechaEmision, null, false));
        (await renovacion.ComprobarSustitucion!(default)).Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado,
            "el Tenant TCE lo ha clasificado mientras tanto en un tipo que no cubre el requisito");
    }

    [Fact]
    public async Task Subir_el_tipo_pedido_crea_un_documento_nuevo_y_no_sustituye_al_equivalente()
    {
        _tipos.ListaTiposDocumento.Add(_curso);
        var (requisito, _) = CubiertoPorEquivalente();
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id) with { EsperabaAlta = true }, default);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
            .Which.TipoDocumentoId.Should().Be(_curso.Id);
    }

    [Theory]
    [InlineData("el Cliente retira la equivalencia")]
    [InlineData("se desactiva el cómputo de equivalencias")]
    [InlineData("el Cliente lo clasifica en otro tipo")]
    [InlineData("se nombra un tipo que no lo cubre")]
    [InlineData("se envía el equivalente como si fuera el tipo pedido")]
    public async Task Una_subida_que_ya_no_corresponde_a_lo_que_cubre_el_requerimiento_no_escribe_nada(string caso)
    {
        _tipos.ListaTiposDocumento.Add(_curso);
        var (requisito, equivalente) = CubiertoPorEquivalente();
        var (handler, mediador, _) = Montar();
        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Single();
        var comando = Subida(requisito, _asignado.Id) with
        {
            TipoEquivalenteNombre = fila.TipoQueCubreNombre,
            Corregir = fila.OriginalParaCotejo,
        };
        switch (caso)
        {
            case "se desactiva el cómputo de equivalencias":
                _equivalencias = new(false);
                (handler, mediador, _) = Montar();
                break;
            case "el Cliente retira la equivalencia":
                _requisitos[0] = _requisitos[0] with { TiposEquivalentesNombres = [] };
                break;
            case "el Cliente lo clasifica en otro tipo":
                _veredictosCorreccion!.Filas.Add(new VeredictoTecDto(_contrato, equivalente.Id, Guid.NewGuid(),
                    EstadoVeredictoTec.Rechazada, null, null, DateTime.UtcNow, equivalente.FechaEmision, null, false));
                break;
            case "se nombra un tipo que no lo cubre":
                comando = comando with { TipoEquivalenteNombre = _seguro.Nombre };
                break;
            default:
                comando = comando with { TipoEquivalenteNombre = null };
                break;
        }

        var resultado = await handler.Handle(comando, default);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_URL_directa_coteja_el_unico_vigente_aunque_otro_original_acredite_el_requerimiento(bool obsoleta)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var a = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddDays(-1)), "clave-original");
        var b = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(a);
        _documentos.ListaDocumentos.Add(b);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        _veredictosCorreccion.Filas.Add(new VeredictoTecDto(_contrato, a.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow, a.FechaEmision, _hoy.AddMonths(1), false));
        var (handler, mediador, _) = Montar(referencias: new());
        var vista = (await mediador.Send(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true))).Single();
        vista.Veredicto!.DocumentoOrigenId.Should().Be(a.Id);
        if (obsoleta)
        {
            _veredictosCorreccion.Filas[0] = _veredictosCorreccion.Filas[0] with { FechaVencimiento = _hoy.AddDays(-1) };
            var c = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-original");
            b.SustituirPor(c, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            _documentos.ListaDocumentos.Add(c);
        }

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), default);
        if (obsoleta)
        {
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
            mediador.Enviados.Should().BeEmpty();
            return;
        }
        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Single().Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(b.Id);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task La_subida_directa_coteja_el_aceptado_vigente_y_no_renueva_su_sucesor(bool abrir, bool sustituido)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var original = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(original);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        _veredictosCorreccion.Filas.Add(new VeredictoTecDto(_contrato, original.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow, original.FechaEmision, null, false));
        var (handler, mediador, _) = Montar(referencias: new());
        var consulta = new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true);
        if (abrir)
        {
            var fila = (await mediador.Send(consulta)).Single();
            fila.Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Aceptada);
            fila.DebeRenovar.Should().BeFalse();
        }
        if (sustituido)
        {
            var nuevo = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-original");
            _documentos.ListaDocumentos.Add(nuevo);
            original.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            (await mediador.Send(consulta)).Single().PendienteDeValidacion!.DocumentoId.Should().Be(nuevo.Id);
        }

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), default);

        if (!abrir || sustituido)
        {
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
            mediador.Enviados.Should().BeEmpty();
            return;
        }
        resultado.EsExitoso.Should().BeTrue();
        var renovacion = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Subject;
        renovacion.Id.Should().Be(original.Id);
        renovacion.Version.Should().Be(original.Version);
        renovacion.ComprobarSustitucion.Should().NotBeNull();
        var cotejar = renovacion.ComprobarSustitucion!;
        (await cotejar(default)).Should().BeNull();
        _veredictosCorreccion.Filas.Clear();
        (await cotejar(default)).Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
    }

    [Fact]
    public async Task La_aceptacion_vencida_del_mismo_original_invalida_la_pestana_anterior()
    {
        var requisito = Requisito(_formacion.Nombre);
        _requisitos[0] = requisito with { VigenciaMeses = 1 };
        Asignar(_asignado);
        var a = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-3), VigenciaDocumento.NoCaduca, "clave-original");
        var b = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
        a.SustituirPor(b, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        _documentos.ListaDocumentos.Add(a);
        _documentos.ListaDocumentos.Add(b);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var anterior = new VeredictoTecDto(_contrato, a.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow, a.FechaEmision, null, false);
        _veredictosCorreccion.Filas.Add(anterior);
        var (handler, mediador, _) = Montar(referencias: new());
        var vista = (await mediador.Send(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true))).Single();
        vista.OriginalParaCotejo!.DocumentoId.Should().Be(b.Id);
        _veredictosCorreccion.Anteriores[b.Id] = a.Id;
        _veredictosCorreccion.Filas.Add(anterior with { DocumentoOrigenId = b.Id, FechaEmision = b.FechaEmision });

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), default);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_renovacion_por_plazo_contractual_coteja_el_original_visto_incluso_tras_un_refresco(bool sustituido)
    {
        var requisito = Requisito(_formacion.Nombre);
        _requisitos[0] = requisito with { VigenciaMeses = 1 };
        Asignar(_asignado);
        var original = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(original);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        _veredictosCorreccion.Filas.Add(new VeredictoTecDto(_contrato, original.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow, original.FechaEmision, null, false));
        var (handler, mediador, _) = Montar(referencias: new());
        var abrir = new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true);
        (await mediador.Send(abrir)).Single().EstadoDocumento.Should().Be(EstadoDocumento.Vencido);
        if (sustituido)
        {
            var nuevo = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-original");
            _documentos.ListaDocumentos.Add(nuevo);
            original.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            (await mediador.Send(abrir)).Single().PendienteDeValidacion!.DocumentoId.Should().Be(nuevo.Id);
        }

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), default);

        if (sustituido)
        {
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
            mediador.Enviados.Should().BeEmpty();
            return;
        }
        resultado.EsExitoso.Should().BeTrue();
        var renovacion = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Subject;
        renovacion.Id.Should().Be(original.Id);
        renovacion.Version.Should().Be(original.Version);
        renovacion.ComprobarSustitucion.Should().NotBeNull();
        var cotejar = renovacion.ComprobarSustitucion!;
        (await cotejar(default)).Should().BeNull();
        _requisitos[0] = requisito;
        (await cotejar(default)).Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        _veredictosCorreccion.Filas.Clear();
        (await cotejar(default)).Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado,
            "el mismo original ahora pendiente de validación tampoco se puede renovar con la vista anterior");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Varios_originales_no_permiten_renovar_sin_cotejo(bool abrir, bool quedaUno)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        for (var n = 1; n <= 2; n++)
            _documentos.ListaDocumentos.Add(Documento.DeTrabajador(_asignado.Id, _formacion.Id,
                _hoy.AddMonths(-n), VigenciaDocumento.NoCaduca, "clave-original"));
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar(referencias: new());
        if (abrir)
        {
            var filas = await mediador.Send(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true));
            filas.Single().DocumentosVigentes.Should().Be(2);
        }
        if (quedaUno)
            _documentos.ListaDocumentos.RemoveAt(0);

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), default);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();
    }

    /// <summary>
    /// El Tenant TEC ve su documento a la espera; el Tenant TCE lo rechaza y el refresco lo enseña. Con
    /// <paramref name="deSustituta"/>, una versión anterior sigue aceptada y lo rechazado es la que la sustituiría.
    /// </summary>
    private async Task<(Documento Rechazado, RequerimientoTecDto Antes, RequerimientoTecDto Despues)>
        RechazarConLaListaAbiertaAsync(MediadorDePrueba mediador, RequisitoTecDto requisito, bool deSustituta)
    {
        var rechazado = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddDays(-2), VigenciaDocumento.NoCaduca, "clave-original");
        if (deSustituta)
        {
            var aceptado = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
            aceptado.SustituirPor(rechazado, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            _documentos.ListaDocumentos.Add(aceptado);
            _veredictosCorreccion!.Filas.Add(new VeredictoTecDto(_contrato, aceptado.Id, requisito.TipoDocumentoId,
                EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow.AddDays(-1), aceptado.FechaEmision, null, false));
            _veredictosCorreccion.Anteriores[rechazado.Id] = aceptado.Id;
        }
        _documentos.ListaDocumentos.Add(rechazado);
        var antes = (await mediador.Send(Abrir)).Single();
        antes.OriginalParaCotejo!.DocumentoId.Should().Be(rechazado.Id, "control: se observa antes del rechazo");
        antes.OriginalParaCotejo.Rechazo.Should().BeNull();

        _veredictosCorreccion!.Filas.Add(new VeredictoTecDto(_contrato, rechazado.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Rechazada, null, "Falta la firma.", DateTime.UtcNow, rechazado.FechaEmision, null, false));
        var despues = (await mediador.Send(Abrir)).Single();
        despues.OriginalParaCotejo!.Rechazo.Should().NotBeNull("control: el refresco ya enseña el rechazo");
        (despues.RechazoSustituta is not null).Should().Be(deSustituta);
        return (rechazado, antes, despues);
    }

    private static readonly ObtenerRequerimientosTecQuery Abrir = new(AvisarSinPermiso: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tras_un_rechazo_con_la_lista_abierta_la_referencia_de_la_fila_sube_a_la_primera(bool deSustituta)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar(referencias: new());
        var (rechazado, _, despues) = await RechazarConLaListaAbiertaAsync(mediador, requisito, deSustituta);

        var resultado = await handler.Handle(
            Subida(requisito, _asignado.Id) with { Corregir = despues.OriginalParaCotejo }, default);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(rechazado.Id);

        // La observación anterior al rechazo no puede sobrevivir a la subida: haría fallar la siguiente sin referencia.
        var nuevo = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-original");
        rechazado.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        _documentos.ListaDocumentos.Add(nuevo);
        (await mediador.Send(Abrir)).Single().OriginalParaCotejo!.DocumentoId.Should().Be(nuevo.Id);
        mediador.Enviados.Clear();

        var siguiente = await handler.Handle(Subida(requisito, _asignado.Id) with { ArchivoUrl = "otra-clave" }, default);

        siguiente.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(nuevo.Id);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Tras_un_rechazo_la_referencia_anterior_o_su_ausencia_dan_original_cambiado(bool deSustituta, bool conReferencia)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar(referencias: new());
        var (_, antes, _) = await RechazarConLaListaAbiertaAsync(mediador, requisito, deSustituta);

        var resultado = await handler.Handle(
            Subida(requisito, _asignado.Id) with { Corregir = conReferencia ? antes.OriginalParaCotejo : null }, default);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_terminar_la_subida_solo_se_conserva_la_observacion_registrada_mientras_tanto_si_es_de_otro_original(bool otroOriginal)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var original = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(original);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var referencias = new ReferenciasCorreccionTec();
        var (handler, mediador, _) = Montar(referencias: referencias);
        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Single();
        referencias.Buscar(fila.Id).Should().BeNull("control: al empezar no hay ninguna observación");
        var nuevo = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-original");
        mediador.AlEnviarComando = () =>
        {
            if (otroOriginal)
            {
                original.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
                _documentos.ListaDocumentos.Add(nuevo);
            }
            mediador.Send(Abrir).GetAwaiter().GetResult();
            referencias.Buscar(fila.Id)!.Original!.DocumentoId.Should().Be(otroOriginal ? nuevo.Id : original.Id, "control: se registra durante la subida");
        };

        var resultado = await handler.Handle(
            Subida(requisito, _asignado.Id) with { Corregir = fila.OriginalParaCotejo }, default);

        resultado.EsExitoso.Should().BeTrue();
        referencias.Buscar(fila.Id)?.Original?.DocumentoId.Should().Be(nuevo.Id);
        (referencias.Buscar(fila.Id) is not null).Should().Be(otroOriginal, "la del original ya sustituido haría fallar la siguiente subida");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_original_desaparece_el_recorrido_completo_termina_en_un_alta_al_segundo_envio(bool diceQueEsperabaAlta)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar(referencias: new());
        // Abrir con el original rechazado a la vista; un refresco no cambia lo capturado.
        var (original, _, abierta) = await RechazarConLaListaAbiertaAsync(mediador, requisito, deSustituta: false);
        original.CorregirVigencia(original.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        (await mediador.Send(Abrir)).Single().OriginalParaCotejo.Should().BeNull("control: el original ya no está vigente");

        // Fallar con la referencia capturada.
        (await handler.Handle(Subida(requisito, _asignado.Id) with { Corregir = abierta.OriginalParaCotejo }, default))
            .Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();

        // Cerrar relee la lista; reabrir parte de la fila nueva, y el reenvío es un alta a la primera.
        var reabierta = (await mediador.Send(Abrir)).Single();
        reabierta.DocumentosVigentes.Should().Be(0);
        var resultado = await handler.Handle(Subida(requisito, _asignado.Id) with
        {
            Corregir = reabierta.OriginalParaCotejo,
            EsperabaAlta = diceQueEsperabaAlta
        }, default);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abrir_el_alta_despues_de_que_el_original_desaparezca_sube_a_la_primera_salvo_que_aparezca_otro(bool apareceOtro)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar(referencias: new());
        var (original, _, _) = await RechazarConLaListaAbiertaAsync(mediador, requisito, deSustituta: false);
        original.CorregirVigencia(original.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddDays(-1)));
        (await mediador.Send(Abrir)).Single().DocumentosVigentes.Should().Be(0, "control: la fila ya enseña un alta");
        if (apareceOtro)
            _documentos.ListaDocumentos.Add(Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca, "clave-original"));

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id) with { EsperabaAlta = true }, default);

        if (apareceOtro)
        {
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
            mediador.Enviados.Should().BeEmpty();
            return;
        }
        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>();
    }

    // Lo que el Tenant TCE puede haber decidido sobre el original que se va a sustituir. Dos seguidas nunca tienen la misma fecha.
    private static readonly string[] Decisiones =
    [
        "sin veredicto", "aceptado", "aceptado después", "rechazado", "rechazado después",
        "acceso en revisión", "acceso validado", "acceso rechazado", "acceso incompleto",
        "pago en revisión", "pago validado", "pago rechazado", "pago rechazado después", "pago incompleto",
    ];

    private static readonly DateTime Decidido = DateTime.UtcNow.AddDays(-3);

    private static VeredictoTecDto? VeredictoDe(string decision, Documento original, RequisitoTecDto acceso, RequisitoTecDto pago)
    {
        if (decision == "sin veredicto")
            return null;
        var fecha = decision.EndsWith("después", StringComparison.Ordinal) ? Decidido.AddHours(1) : Decidido;
        var rechazado = decision.StartsWith("rechazado", StringComparison.Ordinal);
        var nivel = decision.StartsWith("acceso", StringComparison.Ordinal) ? acceso
            : decision.StartsWith("pago", StringComparison.Ordinal) ? pago : null;
        var estado = decision.Contains("en revisión", StringComparison.Ordinal) ? EstadoRevisionNivelTec.Pendiente
            : decision.Contains("validado", StringComparison.Ordinal) ? EstadoRevisionNivelTec.Validada
            : decision.Contains("incompleto", StringComparison.Ordinal) ? EstadoRevisionNivelTec.Incompleta : EstadoRevisionNivelTec.Rechazada;
        return new VeredictoTecDto(acceso.ContratoAccesoId, original.Id, acceso.TipoDocumentoId,
            rechazado ? EstadoVeredictoTec.Rechazada : EstadoVeredictoTec.Aceptada, null, null, nivel is null ? fecha : Decidido,
            original.FechaEmision, original.FechaVencimiento, false)
        {
            Revisiones = nivel is null ? [] : [new RevisionNivelTecDto(nivel.RequisitoId, estado, fecha, false)]
        };
    }

    private (RequisitoTecDto Acceso, Documento Original, Action<string> Decidir) PrepararDecisiones(string contexto)
    {
        var acceso = Requisito(_formacion.Nombre);
        var pago = acceso with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "DeContrato", BloqueaAcceso = false };
        _requisitos.Add(pago);
        Asignar(_asignado);
        var original = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddDays(-1), VigenciaDocumento.VenceEl(_hoy.AddMonths(2)), "clave-original");
        _documentos.ListaDocumentos.Add(original);
        var lector = _veredictosCorreccion = new LectorVeredictosTecFalso();
        var caducado = contexto is "otro vencido y de baja" or "otro vencido";
        if (contexto != "único")
        {
            var otro = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddDays(-1)), "clave-original");
            if (contexto.EndsWith("de baja", StringComparison.Ordinal))
                lector.Bajas[otro.Id] = new OriginalDeBajaTec(_formacion.Id, _asignado.Id, null, otro.CreadoEnUtc);
            else
                _documentos.ListaDocumentos.Add(otro);
            if (contexto == "versión anterior aceptada")
            {
                otro.SustituirPor(original, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
                lector.Anteriores[original.Id] = otro.Id;
            }
            lector.Filas.Add(new VeredictoTecDto(_contrato, otro.Id, acceso.TipoDocumentoId, EstadoVeredictoTec.Aceptada, null, null,
                Decidido.AddDays(-1), otro.FechaEmision, caducado ? _hoy.AddDays(-1) : _hoy.AddMonths(9), false));
        }
        void Decidir(string decision)
        {
            lector.Filas.RemoveAll(f => f.DocumentoOrigenId == original.Id);
            if (VeredictoDe(decision, original, acceso, pago) is { } veredicto)
                lector.Filas.Add(veredicto);
        }
        return (acceso, original, Decidir);
    }

    [Theory]
    [InlineData("único", 0)]
    [InlineData("otro vencido y de baja", 0)]
    [InlineData("otro vencido", 0)]
    [InlineData("otro en vigor", 11)]
    [InlineData("versión anterior aceptada", 0)]
    public async Task La_referencia_solo_coincide_si_la_decision_sobre_el_original_es_la_misma(string contexto, int retenidas)
    {
        var (_, original, decidir) = PrepararDecisiones(contexto);
        var (_, mediador, _) = Montar();
        async Task<OriginalParaCorreccionTec?> LeerAsync(string decision)
        {
            decidir(decision);
            var fila = (await mediador.Send(Abrir)).Single();
            (fila.OriginalParaCotejo is not null).Should().Be(fila.AdmiteSubida, $"«{decision}» solo da referencia si ofrece sustituir");
            fila.OriginalParaCotejo?.DocumentoId.Should().Be(original.Id);
            return fila.OriginalParaCotejo;
        }
        var vistas = new List<OriginalParaCorreccionTec?>();
        foreach (var decision in Decisiones)
            vistas.Add(await LeerAsync(decision));
        vistas.Count(v => v is null).Should().Be(retenidas, "con otro documento validado a la vista solo se sustituye el que la fila nombra, rechazado o a la espera");

        // Los dos cotejos del comando comparan esta referencia por igualdad: aquí van todas las combinaciones.
        for (var despues = 0; despues < Decisiones.Length; despues++)
        {
            var actual = await LeerAsync(Decisiones[despues]);
            for (var antes = 0; antes < Decisiones.Length; antes++)
                (actual is not null && vistas[antes] == actual).Should().Be(actual is not null && antes == despues, $"«{Decisiones[antes]}» -> «{Decisiones[despues]}»");
        }
    }

    /// <summary>
    /// Abre la subida con una decisión a la vista y la envía con otra. Con <paramref name="trasElBloqueo"/>, la decisión llega
    /// cuando el comando real de renovación ya ha superado el primer cotejo y bloquea el original.
    /// </summary>
    private async Task<(Error? Error, bool Escrito, int Bloqueos)> DecidirConElFormularioAbiertoAsync(
        string contexto, string antes, string despues, bool trasElBloqueo)
    {
        var (acceso, original, decidir) = PrepararDecisiones(contexto);
        decidir(antes);
        var (handler, mediador, _) = Montar();
        var (renovar, repositorio) = RenovacionReal(original);
        mediador.AlRenovar = renovar.Handle;
        var visto = (await mediador.Send(Abrir)).Single().OriginalParaCotejo;
        if (trasElBloqueo)
            repositorio.AntesDeBloquear = _ => decidir(despues);
        else
            decidir(despues);

        var resultado = await handler.Handle(Subida(acceso, _asignado.Id) with { Corregir = visto }, default);

        return (resultado.EsFallido ? resultado.Error : null, repositorio.Documentos.Count > 1, repositorio.LecturasBloqueadas);
    }

    private (RenovarDocumentoCommandHandler Handler, DocumentoRepositorioFalso Repositorio) RenovacionReal(Documento original)
    {
        var mundo = new MundoAcreditaciones();
        var repositorio = new DocumentoRepositorioFalso();
        repositorio.Documentos.Add(original);
        return (new RenovarDocumentoCommandHandler(
            repositorio, _tipos, new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(),
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), mundo.Acreditaciones,
            mundo.Servicio(), new SerializacionAltasAcreditacionEmpresaFalsa(), new PublisherFalso(), new UnitOfWorkFalso(),
            new VerificadorArchivoAlmacenadoPermisivo(), mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(), new RelevoDeteccionTrabajadoresFalso()), repositorio);
    }

    [Theory]
    [InlineData("único", false)]
    [InlineData("único", true)]
    [InlineData("otro vencido y de baja", false)]
    [InlineData("otro vencido y de baja", true)]
    public async Task Cualquier_decision_sobrevenida_sobre_el_original_que_se_sustituye_da_original_cambiado(string contexto, bool trasElBloqueo)
    {
        var fallos = new List<string>();
        // Desde el pendiente a todas, cada una a la siguiente y, como control, cada una a sí misma.
        var pares = Decisiones.Select(d => (Antes: Decisiones[0], Despues: d))
            .Concat(Decisiones.Zip(Decisiones.Skip(1).Append(Decisiones[0])))
            .Concat(Decisiones.Select(d => (d, d))).Distinct();
        foreach (var (antes, despues) in pares)
        {
            // Cada combinación parte de cero: una subida que prospera deja sustituido el original.
            var (error, escrito, bloqueos) = await new SubirDocumentoRequerimientoTecCommandTests()
                .DecidirConElFormularioAbiertoAsync(contexto, antes, despues, trasElBloqueo);
            var correcto = antes != despues
                ? error == SubirDocumentoRequerimientoTecErrores.OriginalCambiado && !escrito && bloqueos == (trasElBloqueo ? 1 : 0)
                : error is null && escrito && bloqueos == 1;
            if (!correcto)
                fallos.Add($"{antes} -> {despues}: error={error?.Codigo ?? "ninguno"}, escrito={escrito}, bloqueos={bloqueos}");
        }

        fallos.Should().BeEmpty("con la misma decisión la subida prospera y con cualquier otra no escribe nada");
    }

    /// <summary>
    /// Cuarta ronda de Codex en la PR 731: A, fuera de vigencia en el Tenant TEC, acredita con un nivel por revisar; B, el único
    /// original vigente, no lo sustituye y está aceptado, pero vencido para el nivel. La revisión de A no identifica a B.
    /// </summary>
    private (RequisitoTecDto Requisito, Documento B) PrepararRevisionDeOtroOriginal(
        EstadoRevisionNivelTec revision, EstadoVeredictoTec? sobreB, bool deBaja)
    {
        var requisito = Requisito(_formacion.Nombre);
        _requisitos[0] = requisito with { VigenciaMeses = 1 };
        Asignar(_asignado);
        var a = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddDays(-5), VigenciaDocumento.VenceEl(_hoy.AddDays(-1)), "clave-original");
        var b = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(b);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        if (deBaja)
            _veredictosCorreccion.Bajas[a.Id] = new OriginalDeBajaTec(_formacion.Id, _asignado.Id, null, a.CreadoEnUtc);
        else
            _documentos.ListaDocumentos.Add(a);
        _veredictosCorreccion.Filas.Add(new VeredictoTecDto(_contrato, a.Id, requisito.TipoDocumentoId, EstadoVeredictoTec.Aceptada,
            null, null, Decidido, a.FechaEmision, null, false)
        {
            Revisiones = [new RevisionNivelTecDto(requisito.RequisitoId, revision, Decidido, false)]
        });
        if (sobreB is { } estado)
            _veredictosCorreccion.Filas.Add(new VeredictoTecDto(_contrato, b.Id, requisito.TipoDocumentoId, estado,
                null, null, Decidido, b.FechaEmision, null, false));
        return (requisito, b);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sin_referencia_observada_no_se_sustituye_el_original_que_se_identifica_al_guardar(bool deBaja)
    {
        var (requisito, b) = PrepararRevisionDeOtroOriginal(EstadoRevisionNivelTec.Rechazada, EstadoVeredictoTec.Aceptada, deBaja);
        var (handler, mediador, _) = Montar(referencias: new());
        var abierta = (await mediador.Send(Abrir)).Single();
        abierta.DocumentosVigentes.Should().Be(1);
        abierta.Veredicto!.Estado.Should().Be(EstadoVeredictoTec.Rechazada, "control: la fila pide corregir");
        abierta.OriginalParaCotejo.Should().BeNull("control: lo revisado no es el original vigente");
        abierta.AdmiteSubida.Should().BeFalse();
        abierta.OtroOriginalVigente.Should().BeTrue();
        var enviada = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));

        // Con el formulario abierto, el Tenant TCE rechaza B y la lectura pasa a identificarlo.
        _veredictosCorreccion!.Filas[1] = _veredictosCorreccion.Filas[1] with { Estado = EstadoVeredictoTec.Rechazada };
        (await mediador.Send(new ObtenerRequerimientosTecQuery())).Single().OriginalParaCotejo!.DocumentoId.Should().Be(b.Id);

        var resultado = await handler.Handle(enviada, default);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();
    }

    /// <summary>Sobre un mundo ya preparado: qué ofrece la fila y qué hace el comando con lo que ella enseña y sin nada observado.</summary>
    private async Task<(RequerimientoTecDto Fila, Error? ComoLaFila, Error? SinObservar, int EscritosSinObservar)> SubirSegunLaFilaAsync(
        RequisitoTecDto requisito)
    {
        var (handler, mediador, _) = Montar();
        var fila = (await mediador.Send(Abrir)).Single();
        var sinObservar = await handler.Handle(Subida(requisito, _asignado.Id), default);
        var escritos = mediador.Enviados.Count;
        var comoLaFila = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), default);
        return (fila, comoLaFila.EsFallido ? comoLaFila.Error : null, sinObservar.EsFallido ? sinObservar.Error : null, escritos);
    }

    private static List<(string Nombre, Func<SubirDocumentoRequerimientoTecCommandTests, RequisitoTecDto> Preparar)> Mundos()
    {
        var mundos = new List<(string Nombre, Func<SubirDocumentoRequerimientoTecCommandTests, RequisitoTecDto> Preparar)>
        {
            ("sin documento", t => { var r = t.Requisito(t._formacion.Nombre); t.Asignar(t._asignado); return r; }),
        };
        foreach (var contexto in new[] { "único", "otro vencido y de baja", "otro vencido", "otro en vigor", "otro en vigor y de baja",
                     "versión anterior aceptada" })
            foreach (var decision in Decisiones)
                foreach (var vigente in new[] { true, false })
                    mundos.Add(($"{contexto} / {decision} / vigente={vigente}", t =>
                    {
                        var (acceso, original, decidir) = t.PrepararDecisiones(contexto);
                        decidir(decision);
                        if (!vigente)
                            original.CorregirVigencia(original.FechaEmision, VigenciaDocumento.VenceEl(t._hoy.AddDays(-1)));
                        return acceso;
                    }
                    ));
        foreach (var revision in Enum.GetValues<EstadoRevisionNivelTec>())
            foreach (var sobreB in new EstadoVeredictoTec?[] { null, EstadoVeredictoTec.Aceptada, EstadoVeredictoTec.Rechazada })
                foreach (var deBaja in new[] { false, true })
                    mundos.Add(($"revisión de otro original {revision} / {sobreB} / baja={deBaja}",
                        t => t.PrepararRevisionDeOtroOriginal(revision, sobreB, deBaja).Requisito));
        foreach (var pago in new[] { false, true })
            foreach (var conOtro in new[] { false, true })
                mundos.Add(($"{(pago ? "subsanar el pago" : "renovar")} / con otro aceptado={conOtro}", t => t.PrepararRenovarOPago(pago, conOtro).Requisito));
        return mundos;
    }

    /// <summary>A, aceptado y a la vista, toca renovarlo o subsanar su pago. Con otro, A está de baja y B, también aceptado, es el único vigente.</summary>
    private (RequisitoTecDto Requisito, Documento Vigente) PrepararRenovarOPago(bool pago, bool conOtro)
    {
        var requisito = Requisito(_formacion.Nombre);
        _requisitos[0] = requisito with { VigenciaMeses = pago ? 12 : 1 };
        var nivelPago = requisito with { RequisitoId = Guid.NewGuid(), CapaPlantilla = "DeContrato", BloqueaAcceso = false, VigenciaMeses = 1 };
        if (pago)
            _requisitos.Add(nivelPago);
        Asignar(_asignado);
        var a = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddDays(pago ? -5 : -40), VigenciaDocumento.NoCaduca, "clave-original");
        var b = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(conOtro ? b : a);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        if (conOtro)
            _veredictosCorreccion.Bajas[a.Id] = new OriginalDeBajaTec(_formacion.Id, _asignado.Id, null, a.CreadoEnUtc);
        foreach (var documento in conOtro ? new[] { a, b } : [a])
            _veredictosCorreccion.Filas.Add(new VeredictoTecDto(_contrato, documento.Id, requisito.TipoDocumentoId, EstadoVeredictoTec.Aceptada,
                null, null, Decidido, documento.FechaEmision, null, false)
            {
                Revisiones = pago && documento == a ? [new RevisionNivelTecDto(nivelPago.RequisitoId, EstadoRevisionNivelTec.Rechazada, Decidido, false)] : []
            });
        return (requisito, conOtro ? b : a);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Renovar_un_vencido_o_subsanar_el_pago_solo_sustituye_el_validado_que_ensena_la_fila(bool pago, bool conOtro)
    {
        var (requisito, vigente) = PrepararRenovarOPago(pago, conOtro);
        var (handler, mediador, _) = Montar();
        var fila = (await mediador.Send(Abrir)).Single();
        fila.DebeRenovar.Should().Be(!pago, "control: toca renovar");
        (fila.SubsanacionPago is not null).Should().Be(pago, "control: toca subsanar el pago");
        (fila.Veredicto!.DocumentoOrigenId == vigente.Id).Should().Be(!conOtro, "control: la fila enseña A");

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id) with
        {
            Corregir = (fila with { OtroOriginalVigente = false }).OriginalParaCotejo
        }, default);

        fila.AdmiteSubida.Should().Be(!conOtro);
        fila.OtroOriginalVigente.Should().Be(conOtro);
        if (conOtro)
        {
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
            mediador.Enviados.Should().BeEmpty();
            return;
        }
        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(vigente.Id);
    }

    /// <summary>Quinta ronda de Codex en la PR 731: con dos aceptados independientes, la fila enseña uno y «Subir» sustituía el otro.</summary>
    [Fact]
    public async Task Toda_fila_validada_que_ofrece_subir_ensena_o_nombra_el_documento_que_pasa_al_historial()
    {
        var fallos = new List<string>();
        var rutas = new List<(string Ruta, bool Admite)>();
        foreach (var (nombre, preparar) in Mundos())
        {
            var prueba = new SubirDocumentoRequerimientoTecCommandTests();
            var requisito = preparar(prueba);
            var (handler, mediador, _) = prueba.Montar();
            var fila = (await mediador.Send(Abrir)).Single();
            if (fila is not { Veredicto: { Estado: EstadoVeredictoTec.Aceptada } aceptacion, DocumentosVigentes: 1 })
                continue;
            var vigente = prueba._documentos.ListaDocumentos.Single(d => !d.EstaSustituido
                && DocumentoEfectivo.ValidoHoy(d.EstadoVigencia, d.FechaVencimiento, prueba._hoy, d.EsRenuncia));
            var (renovar, _) = prueba.RenovacionReal(vigente);
            mediador.AlRenovar = renovar.Handle;
            // Se envía el vigente aunque la fila no lo ofrezca: el comando tiene que aplicar la misma regla.
            var subida = Subida(requisito, prueba._asignado.Id) with
            {
                Corregir = (fila with { OtroOriginalVigente = false }).OriginalParaCotejo
            };
            var resultado = await handler.Handle(subida, default);

            if (fila.AdmiteSubida != resultado.EsExitoso || vigente.EstaSustituido != resultado.EsExitoso)
                fallos.Add($"{nombre}: admite={fila.AdmiteSubida}, subida={resultado.EsExitoso}, al historial={vigente.EstaSustituido}");
            if (fila.OriginalParaCotejo?.DocumentoId != (fila.AdmiteSubida ? vigente.Id : null))
                fallos.Add($"{nombre}: anuncia otro documento que el que pasa al historial");
            var nombrados = new[] { aceptacion.DocumentoOrigenId, fila.RechazoSustituta?.DocumentoOrigenId, fila.RechazoIndependiente?.DocumentoOrigenId,
                fila.PendienteDeValidacion?.DocumentoId };
            if (fila.AdmiteSubida != nombrados.Contains(vigente.Id))
                fallos.Add($"{nombre}: admite={fila.AdmiteSubida}, pero la fila {(fila.AdmiteSubida ? "no " : "")}enseña ni nombra el vigente");
            rutas.Add((fila.SubsanacionPago is not null ? "pago" : fila.DebeRenovar ? "renovar" : "sustituir", fila.AdmiteSubida));
        }

        fallos.Should().BeEmpty();
        rutas.Distinct().Should().BeEquivalentTo([("pago", true), ("pago", false), ("renovar", true), ("renovar", false), ("sustituir", true), ("sustituir", false)],
            "control: cada ruta tiene filas que ofrecen subir y filas que no");
    }

    /// <summary>
    /// El documento que pasa al historial es el que identifica la referencia, con sus propias fechas, aunque la fila enseñe otro.
    /// Que el formulario pinte las fechas de la referencia que envía lo prueba RequerimientosTenantTecConBackendTests.
    /// </summary>
    [Fact]
    public async Task Toda_subida_ofrecida_pasa_al_historial_el_documento_cuyas_fechas_lleva_la_referencia()
    {
        var fallos = new List<string>();
        var (altas, sustituyeElDeLaFila, sustituyeOtro) = (0, 0, 0);
        foreach (var (nombre, preparar) in Mundos())
        {
            var prueba = new SubirDocumentoRequerimientoTecCommandTests();
            var requisito = preparar(prueba);
            var (handler, mediador, _) = prueba.Montar();
            var fila = (await mediador.Send(Abrir)).Single();
            if (!fila.AdmiteSubida)
                continue;
            var referencia = fila.OriginalParaCotejo;
            if (prueba._documentos.ListaDocumentos.SingleOrDefault(d => d.Id == referencia?.DocumentoId) is { } original)
            {
                var (renovar, _) = prueba.RenovacionReal(original);
                mediador.AlRenovar = renovar.Handle;
            }
            var yaSustituidos = prueba._documentos.ListaDocumentos.Where(d => d.EstaSustituido).Select(d => d.Id).ToList();

            var resultado = await handler.Handle(Subida(requisito, prueba._asignado.Id) with
            {
                Corregir = referencia,
                EsperabaAlta = referencia is null
            }, default);

            var alHistorial = prueba._documentos.ListaDocumentos.Where(d => d.EstaSustituido && !yaSustituidos.Contains(d.Id)).ToList();
            if (resultado.EsFallido)
                fallos.Add($"{nombre}: {resultado.Error.Codigo}");
            // Por campos: la igualdad de las fechas no dice nada, a propósito.
            var identificado = referencia is null ? [] : new[] { (referencia.DocumentoId, referencia.Fechas.SubidoEnUtc, referencia.Fechas.Emision) };
            if (!alHistorial.Select(d => (d.Id, d.CreadoEnUtc, d.FechaEmision)).SequenceEqual(identificado))
                fallos.Add($"{nombre}: al historial={alHistorial.Count}, y la referencia identifica otro documento");
            if (referencia is null)
                altas++;
            else if (fila.Veredicto is { } veredicto && veredicto.DocumentoOrigenId != referencia.DocumentoId)
                sustituyeOtro++;
            else
                sustituyeElDeLaFila++;
        }

        fallos.Should().BeEmpty();
        altas.Should().BeGreaterThan(0, "control: hay altas");
        sustituyeElDeLaFila.Should().BeGreaterThan(0, "control: hay filas que enseñan el documento que se sustituye");
        sustituyeOtro.Should().BeGreaterThan(0, "control: hay filas que enseñan otro (sexta ronda de Codex en la PR 731)");
    }

    [Fact]
    public void Las_fechas_del_original_no_cambian_la_igualdad_de_la_referencia()
    {
        var referencia = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()) { Fechas = new(DateTime.UtcNow, _hoy) };
        var otrasFechas = referencia with { Fechas = new(DateTime.UtcNow.AddDays(-9), _hoy.AddDays(-9)) };

        otrasFechas.Should().Be(referencia);
        otrasFechas.GetHashCode().Should().Be(referencia.GetHashCode());
        (referencia with { Version = Guid.NewGuid() }).Should().NotBe(referencia, "control: la versión sí cuenta");
    }

    [Fact]
    public async Task Nunca_se_guarda_sin_observar_el_original_y_toda_fila_que_admite_subir_lleva_que_enviar()
    {
        var fallos = new List<string>();
        var (ofrecidas, conOtroVigente) = (0, 0);
        foreach (var (nombre, preparar) in Mundos())
        {
            // Cada mundo parte de cero: una subida que prospera cambia el siguiente cotejo.
            var prueba = new SubirDocumentoRequerimientoTecCommandTests();
            var (fila, comoLaFila, sinObservar, escritos) = await prueba.SubirSegunLaFilaAsync(preparar(prueba));
            var observable = fila.OriginalParaCotejo is not null || fila.DocumentosVigentes == 0;
            if (sinObservar != SubirDocumentoRequerimientoTecErrores.OriginalCambiado || escritos != 0)
                fallos.Add($"{nombre}: sin observar nada, error={sinObservar?.Codigo ?? "ninguno"}, escritos={escritos}");
            if (fila.AdmiteSubida && !observable)
                fallos.Add($"{nombre}: ofrece subir sin nada que enviar");
            if (fila.AdmiteSubida != (comoLaFila is null))
                fallos.Add($"{nombre}: admite={fila.AdmiteSubida}, pero la subida responde {comoLaFila?.Codigo ?? "éxito"}");
            if (fila.OtroOriginalVigente == observable || fila is { OtroOriginalVigente: true, AdmiteSubida: true })
                fallos.Add($"{nombre}: OtroOriginalVigente={fila.OtroOriginalVigente}, observable={observable}");
            ofrecidas += fila.AdmiteSubida ? 1 : 0;
            conOtroVigente += fila.OtroOriginalVigente ? 1 : 0;
        }

        fallos.Should().BeEmpty();
        ofrecidas.Should().BeGreaterThan(0, "control: hay filas que admiten la subida");
        conOtroVigente.Should().BeGreaterThan(0, "control: hay filas con otro original vigente");
    }

    [Theory]
    [InlineData("acceso en revisión")]
    [InlineData("acceso validado")]
    [InlineData("acceso rechazado")]
    [InlineData("acceso incompleto")]
    [InlineData("pago en revisión")]
    [InlineData("pago validado")]
    [InlineData("pago rechazado")]
    [InlineData("pago incompleto")]
    public async Task La_subida_prospera_si_lo_unico_que_cambia_es_que_la_revision_queda_conservada(string decision)
    {
        var (acceso, original, decidir) = PrepararDecisiones("único");
        decidir(decision);
        var (handler, mediador, _) = Montar();
        var abierta = await ComoLaPantallaAsync(mediador, Subida(acceso, _asignado.Id));
        abierta.Corregir.Should().NotBeNull();
        var fila = _veredictosCorreccion!.Filas.Single();
        _veredictosCorreccion.Filas[0] = fila with { Revisiones = fila.Revisiones!.Select(r => r with { Conservada = true }).ToList() };

        var resultado = await handler.Handle(abierta, default);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(original.Id);
    }

    [Fact]
    public void Conservar_una_revision_tras_un_reingreso_no_es_una_decision_nueva()
    {
        var nivel = Guid.NewGuid();
        var revision = new RevisionNivelTecDto(nivel, EstadoRevisionNivelTec.Validada, Decidido, false);
        DecisionObservadaTec? Con(RevisionNivelTecDto r) => DecisionObservadaTec.De(new VeredictoTecDto(_contrato, Guid.NewGuid(), Guid.NewGuid(),
            EstadoVeredictoTec.Aceptada, null, null, Decidido, _hoy, null, false)
        { Revisiones = [r] }, [nivel]);

        Con(revision with { Conservada = true }).Should().Be(Con(revision));
        Con(revision with { Estado = EstadoRevisionNivelTec.Pendiente }).Should().NotBe(Con(revision));
        Con(revision with { FechaUtc = Decidido.AddTicks(1) }).Should().NotBe(Con(revision));
    }

    [Fact]
    public void La_decision_distingue_el_veredicto_aunque_coincida_la_fecha()
    {
        var aceptado = new VeredictoTecDto(_contrato, Guid.NewGuid(), Guid.NewGuid(), EstadoVeredictoTec.Aceptada,
            null, null, Decidido, _hoy, null, false);

        DecisionObservadaTec.De(aceptado, []).Should().Be(DecisionObservadaTec.De(aceptado with { }, []), "control: la misma decisión");
        DecisionObservadaTec.De(aceptado with { Estado = EstadoVeredictoTec.Rechazada }, []).Should().NotBe(DecisionObservadaTec.De(aceptado, []));
        DecisionObservadaTec.De(null, []).Should().BeNull();
    }

    [Fact]
    public async Task La_decision_de_un_nivel_que_el_requerimiento_no_cubre_no_impide_la_subida()
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var original = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(original);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var aceptado = new VeredictoTecDto(_contrato, original.Id, requisito.TipoDocumentoId, EstadoVeredictoTec.Aceptada,
            null, null, Decidido, original.FechaEmision, null, false);
        _veredictosCorreccion.Filas.Add(aceptado);
        var (handler, mediador, _) = Montar();
        var visto = (await mediador.Send(Abrir)).Single().OriginalParaCotejo;
        _veredictosCorreccion.Filas[0] = aceptado with
        {
            Revisiones = [new RevisionNivelTecDto(Guid.NewGuid(), EstadoRevisionNivelTec.Pendiente, Decidido, false)]
        };

        (await handler.Handle(Subida(requisito, _asignado.Id) with { Corregir = visto }, default)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    public async Task Tras_el_reingreso_el_original_del_corte_no_impide_el_alta(TratamientoRequisitosReingreso tratamiento)
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var anterior = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(anterior);
        _requisitos[0] = requisito with { TratamientoReingreso = tratamiento, ReingresoEnUtc = anterior.CreadoEnUtc };
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var (handler, mediador, _) = Montar(referencias: new());
        var filas = await mediador.Send(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true));
        filas.Single().DocumentosVigentes.Should().Be(0);

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), default);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Subsanar_exige_el_mismo_rechazo_aunque_la_version_siga_vigente(bool cambio, bool reingreso)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var original = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
        _documentos.ListaDocumentos.Add(original);
        if (reingreso)
        {
            var anterior = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-3), VigenciaDocumento.NoCaduca, "clave-original");
            var corte = original.CreadoEnUtc.AddMinutes(-1);
            typeof(CaeManager.Domain.Common.EntidadBase).GetProperty(nameof(anterior.CreadoEnUtc))!.SetValue(anterior, corte);
            _documentos.ListaDocumentos.Add(anterior);
            _requisitos[0] = requisito with
            {
                TratamientoReingreso = CaeManager.Domain.Inbound.ContratosAcceso.TratamientoRequisitosReingreso.Rechazar,
                ReingresoEnUtc = corte
            };
        }
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var fecha = DateTime.UtcNow;
        _veredictosCorreccion.Filas.Add(new VeredictoTecDto(requisito.ContratoAccesoId, original.Id,
            requisito.TipoDocumentoId, EstadoVeredictoTec.Rechazada, null, null, fecha,
            original.FechaEmision, original.FechaVencimiento, false));
        var (handler, mediador, _) = Montar();
        var peticion = Subida(requisito, _asignado.Id) with
        {
            Corregir = new(original.Id, original.Version)
            {
                Decision = DecisionObservadaTec.De(_veredictosCorreccion.Filas.Single(), [requisito.RequisitoId]),
                Rechazo = new(requisito.ContratoAccesoId, requisito.TipoDocumentoId,
                    cambio ? fecha.AddMinutes(-1) : fecha, false, null)
            }
        };
        var resultado = await handler.Handle(peticion, default);
        if (cambio)
        {
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
            mediador.Enviados.Should().BeEmpty();
        }
        else
        {
            resultado.EsExitoso.Should().BeTrue();
            mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>();
        }
    }

    [Theory]
    [InlineData("vigente")]
    [InlineData("ya validado")]
    [InlineData("otra versión")]
    [InlineData("otro original")]
    [InlineData("varios vigentes")]
    [InlineData("retirado")]
    [InlineData("sin versión")]
    [InlineData("en revisión")]
    [InlineData("revisión distinta")]
    [InlineData("revisión confirmada")]
    [InlineData("sin referencia a revisión")]
    public async Task Una_correccion_solo_renueva_el_original_visto_por_el_Tenant_TEC(string caso)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var original = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
        if (caso != "retirado")
            _documentos.ListaDocumentos.Add(original);
        if (caso == "varios vigentes")
            _documentos.ListaDocumentos.Add(Documento.DeTrabajador(_asignado.Id, _formacion.Id,
                _hoy.AddMonths(-3), VigenciaDocumento.VenceEl(_hoy.AddDays(1)), "clave-original"));
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        var revision = new RevisionNivelTecDto(requisito.RequisitoId, EstadoRevisionNivelTec.Pendiente, DateTime.UtcNow, false);
        var revisando = caso.Contains("revisión", StringComparison.Ordinal);
        if (caso == "ya validado" || revisando)
            _veredictosCorreccion.Filas.Add(new VeredictoTecDto(requisito.ContratoAccesoId, original.Id,
                requisito.TipoDocumentoId, EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow,
                original.FechaEmision, original.FechaVencimiento, false)
            {
                Revisiones = !revisando ? [] : [caso == "revisión confirmada"
                    ? revision with { Estado = EstadoRevisionNivelTec.Validada } : revision]
            });
        var (handler, mediador, _) = Montar();
        var correccion = Subida(requisito, _asignado.Id) with
        {
            Corregir = new(caso == "otro original" ? Guid.NewGuid() : original.Id,
                caso switch { "otra versión" => Guid.NewGuid(), "sin versión" => Guid.Empty, _ => original.Version })
            {
                Decision = DecisionObservadaTec.De(_veredictosCorreccion.Filas.SingleOrDefault(), [requisito.RequisitoId]),
                RevisionPendiente = !revisando || caso == "sin referencia a revisión" ? null
                    : caso == "revisión distinta" ? revision with { FechaUtc = revision.FechaUtc.AddMinutes(-1) } : revision
            }
        };

        var resultado = await handler.Handle(correccion, default);

        if (caso is "vigente" or "en revisión")
        {
            resultado.EsExitoso.Should().BeTrue();
            var renovacion = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Subject;
            renovacion.Id.Should().Be(original.Id);
            renovacion.Version.Should().Be(original.Version);
        }
        else
        {
            resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
            mediador.Enviados.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_clave_del_PDF_de_otro_Trabajador_no_sirve_para_alta_ni_renovacion(bool renovacion)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var subida = Subida(requisito, _asignado.Id);
        var vigencia = VigenciaDocumento.VenceEl(_hoy.AddMonths(1));
        _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
            _noAsignado.Id, _formacion.Id, _hoy.AddMonths(-2), vigencia, subida.ArchivoUrl));
        if (renovacion)
            _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
                _asignado.Id, _formacion.Id, _hoy.AddMonths(-2), vigencia, "clave-propia"));
        var (handler, mediador, _) = Montar();
        subida = await ComoLaPantallaAsync(mediador, subida);

        var resultado = await handler.Handle(subida, CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RequerimientoTec.ArchivoYaUtilizado");
        mediador.Enviados.Should().BeEmpty();
        mediador.Publicados.Should().BeEmpty();
        _senalizador.Senaladas.Should().BeEmpty();
    }

    [Fact]
    public async Task Tras_crear_el_documento_emite_una_senal_con_el_id_creado()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        // Mata: no llamar al senalizador, o pasarle el id del tipo o del sujeto en vez del Documento creado.
        resultado.EsExitoso.Should().BeTrue();
        _senalizador.Senaladas.Should().Equal([mediador.IdDevuelto]);
        _senalizador.PerfilesSenalados.Should().BeEmpty("la subida a un requerimiento no señala perfiles");
    }

    [Fact]
    public async Task Tras_renovar_el_documento_emite_la_senal_con_el_id_que_devuelve_la_renovacion_y_no_con_el_sustituido()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var vigente = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), "clave-original");
        _documentos.ListaDocumentos.Add(vigente);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        // Mata: señalar el Documento sustituido (vigente.Id), que la renovación saca del alcance de X-1.
        resultado.EsExitoso.Should().BeTrue();
        // Control de la rama: el mediador de prueba devuelve el mismo id para crear y renovar, así que solo lo que se envió
        // demuestra que se tomó la renovación (mata ignorar el Documento vigente y enviar siempre el alta).
        mediador.Enviados.OfType<RenovarDocumentoCommand>().Should().ContainSingle().Which.Id.Should().Be(vigente.Id);
        mediador.Enviados.OfType<CrearDocumentoCommand>().Should().BeEmpty();
        _senalizador.Senaladas.Should().Equal([mediador.IdDevuelto]);
        _senalizador.Senaladas.Should().NotContain(vigente.Id);
    }

    [Fact]
    public async Task La_senal_se_emite_aunque_el_token_de_la_peticion_se_cancele_tras_confirmar_la_subida()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        using var peticion = new CancellationTokenSource();
        // El usuario cierra la pestaña mientras el comando de Documentos confirma la subida.
        mediador.AlEnviarComando = peticion.Cancel;

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), peticion.Token);

        // Mata: pasar al señalizador el token cancelado de la petición e impedir el aviso inmediato.
        resultado.EsExitoso.Should().BeTrue();
        peticion.IsCancellationRequested.Should().BeTrue("control: la petición sí quedó cancelada");
        _senalizador.Senaladas.Should().Equal([mediador.IdDevuelto]);
        var token = _senalizador.Tokens.Should().ContainSingle().Subject;
        token.IsCancellationRequested.Should().BeFalse();
        token.CanBeCanceled.Should().BeFalse("la señal va con CancellationToken.None");
    }

    [Fact]
    public async Task Si_el_comando_de_Documentos_falla_no_emite_ninguna_senal()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        mediador.ComandoFalla = true;

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        // Mata: señalar antes de mirar el resultado (avisaría de un Documento que no existe).
        resultado.EsFallido.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle("control: el comando se envió y fue él quien falló");
        _senalizador.Senaladas.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_subida_rechazada_antes_de_escribir_no_emite_ninguna_senal()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, _, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _noAsignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Codigo);
        _senalizador.Senaladas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_transitorio_reintenta_solo_la_senal_del_documento_renovado_aunque_se_cancele_la_peticion()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
            _asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), "clave-original"));
        var registro = new RegistroQueCapturaTodo<SubirDocumentoRequerimientoTecCommandHandler>();
        var (handler, mediador, _) = Montar(registro: registro);
        using var peticion = new CancellationTokenSource();
        mediador.AlEnviarComando = peticion.Cancel;
        _senalizador.Fallos.Enqueue(new FalloTransitorio());

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), peticion.Token);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(mediador.IdDevuelto);
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>();
        _senalizador.Senaladas.Should().Equal([mediador.IdDevuelto, mediador.IdDevuelto]);
        _senalizador.Tokens.Should().Equal([CancellationToken.None, CancellationToken.None]);
        registro.Entradas.Should().NotContain(e => e.Nivel == LogLevel.Warning);
    }

    [Fact]
    public async Task Tras_agotar_el_tiempo_de_espera_si_el_reintento_falla_registra_solo_el_ultimo_fallo_sin_repetir_el_alta()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var registro = new RegistroQueCapturaTodo<SubirDocumentoRequerimientoTecCommandHandler>();
        var (handler, mediador, _) = Montar(registro: registro);
        _senalizador.Fallos.Enqueue(new TimeoutException(CorreoPersonal));
        _senalizador.Fallos.Enqueue(new FalloTransitorio());

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(mediador.IdDevuelto);
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>();
        _senalizador.Senaladas.Should().Equal([mediador.IdDevuelto, mediador.IdDevuelto]);
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"DocumentoId={resultado.Valor}").And.Contain($"Diagnostico={nameof(FalloTransitorio)}");
    }

    [Fact]
    public async Task Un_fallo_transitorio_envuelto_por_la_estrategia_de_reintentos_tambien_se_reintenta()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var registro = new RegistroQueCapturaTodo<SubirDocumentoRequerimientoTecCommandHandler>();
        var (handler, mediador, _) = Montar(registro: registro);
        // Como llega de EF al agotar su estrategia: InvalidOperationException (RetryLimitExceededException) con el fallo real dentro.
        _senalizador.Fallos.Enqueue(new InvalidOperationException("reintentos agotados", new FalloTransitorio()));

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>();
        _senalizador.Senaladas.Should().Equal([mediador.IdDevuelto, mediador.IdDevuelto]);
        registro.Entradas.Should().NotContain(e => e.Nivel == LogLevel.Warning);
    }

    [Fact]
    public async Task Si_la_senal_falla_la_subida_sigue_siendo_un_exito_con_el_id_del_documento()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var registro = new RegistroQueCapturaTodo<SubirDocumentoRequerimientoTecCommandHandler>();
        var (handler, mediador, _) = Montar(registro: registro);
        _senalizador.Fallos.Enqueue(new InvalidOperationException(CorreoPersonal));

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        // Mata: dejar que la excepción de la señal salga del handler (la subida guardada parecería fallida y se repetiría).
        _senalizador.Senaladas.Should().ContainSingle("un fallo no transitorio no se reintenta");
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(mediador.IdDevuelto);
        registro.DebeEstarLimpioDeDatosPersonales(CorreoPersonal);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido.Should()
            .Contain($"No se pudo emitir la señal Inbound del Documento {resultado.Valor}; la subida queda hecha.")
            .And.Contain($"DocumentoId={resultado.Valor}").And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task Subir_tras_el_rechazo_vencido_renueva_la_misma_cadena_y_coteja_el_rechazo()
    {
        var requisito = Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var a = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.NoCaduca, "clave-original");
        var b = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy.AddMonths(-1), VigenciaDocumento.VenceEl(_hoy.AddDays(-1)), "clave-original");
        a.SustituirPor(b, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        _documentos.ListaDocumentos.Add(a);
        _documentos.ListaDocumentos.Add(b);
        _veredictosCorreccion = new LectorVeredictosTecFalso();
        _veredictosCorreccion.Filas.Add(new VeredictoTecDto(_contrato, a.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Aceptada, null, null, DateTime.UtcNow, a.FechaEmision, null, false));
        _veredictosCorreccion.Filas.Add(new VeredictoTecDto(_contrato, b.Id, requisito.TipoDocumentoId,
            EstadoVeredictoTec.Rechazada, null, "Ilegible", DateTime.UtcNow, b.FechaEmision, b.FechaVencimiento, false));
        _veredictosCorreccion.Anteriores[b.Id] = a.Id;
        var (handler, mediador, _) = Montar(referencias: new());
        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery(AvisarSinPermiso: true))).Single();
        fila.DocumentosVigentes.Should().Be(0);
        fila.Veredicto!.DocumentoOrigenId.Should().Be(a.Id);
        (await handler.Handle(Subida(requisito, _asignado.Id), default)).EsExitoso.Should().BeTrue();
        var renovar = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Subject;
        renovar.Id.Should().Be(b.Id);
        renovar.Version.Should().Be(b.Version);
        var comprobar = renovar.ComprobarSustitucion!;
        (await comprobar(default)).Should().BeNull();
        _veredictosCorreccion.Filas.RemoveAt(1);
        (await comprobar(default)).Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
    }

    [Fact]
    public async Task Un_documento_vencido_no_es_vigente_y_se_crea_uno_nuevo()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
            _asignado.Id, _formacion.Id, _hoy.AddYears(-2), VigenciaDocumento.VenceEl(_hoy.AddDays(-1)), "clave-original"));
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>();
    }

    [Theory]
    [InlineData(EstadoAsignacionTrabajadorContrato.Rechazada, false, false)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Rechazada, false, true)]
    [InlineData(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, true, false)]
    [InlineData(EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar, true, true)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Confirmada, true, false)]
    [InlineData(EstadoAsignacionTrabajadorContrato.Confirmada, true, true)]
    public async Task Una_asignacion_rechazada_o_retirada_impide_el_alta_y_la_renovacion_aunque_haya_otra_en_otro_contrato(
        EstadoAsignacionTrabajadorContrato estado, bool retirada, bool conDocumento)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _asignaciones.FijarEstado(_contrato, _asignado.Id, estado);
        if (retirada)
            _asignaciones.Asignaciones.Single().Retirar(Guid.NewGuid(), DateTime.UtcNow);
        var otroContrato = Guid.NewGuid();
        _requisitos.Add(requisito with { ContratoAccesoId = otroContrato });
        AsignarA(otroContrato, _asignado);
        if (conDocumento)
            _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
                _asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), "clave-original"));
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Codigo);
        mediador.Enviados.Should().BeEmpty();
        _senalizador.Senaladas.Should().BeEmpty();
    }

    // Revisión Codex de la PR #568, hallazgo 1: una retirada o un rechazo que se confirman mientras la subida espera el bloqueo
    // de la asignación se ven, porque toda la comprobación va después del bloqueo; validar antes y bloquear solo la escritura
    // dejaría pasar esta subida.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Una_retirada_o_un_rechazo_confirmados_mientras_la_subida_espera_el_bloqueo_la_rechazan_sin_escribir(
        bool retirada, bool conDocumento)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        if (conDocumento)
            _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
                _asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), "clave-original"));
        _bloqueo.MientrasEspera = () =>
        {
            if (retirada)
                _asignaciones.Asignaciones.Single().Retirar(Guid.NewGuid(), DateTime.UtcNow);
            else
                _asignaciones.FijarEstado(_contrato, _asignado.Id, EstadoAsignacionTrabajadorContrato.Rechazada);
        };
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Codigo);
        _bloqueo.Bloqueadas.Should().Equal([(_contrato, _asignado.Id)]);
        mediador.Enviados.Should().BeEmpty();
        _senalizador.Senaladas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_subida_de_un_Trabajador_comprueba_y_escribe_con_su_asignacion_bloqueada_y_senala_despues(bool conDocumento)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        if (conDocumento)
            _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
                _asignado.Id, _formacion.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), "clave-original"));
        var (handler, mediador, lector) = Montar();
        var lecturasAlBloquear = -1;
        _bloqueo.MientrasEspera = () => lecturasAlBloquear = lector.Llamadas;
        var escrituraDentro = new List<bool>();
        mediador.AlEnviarComando = () => escrituraDentro.Add(_bloqueo.Dentro);
        var publicacionDentro = new List<bool>();
        mediador.AlPublicar = () => publicacionDentro.Add(_bloqueo.Dentro);
        var senalDentro = new List<bool>();
        _senalizador.AlSenalar = () => senalDentro.Add(_bloqueo.Dentro);

        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));
        var lecturasDeLaPantalla = lector.Llamadas;

        var resultado = await handler.Handle(subida, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _bloqueo.Bloqueadas.Should().Equal([(_contrato, _asignado.Id)]);
        lecturasAlBloquear.Should().Be(lecturasDeLaPantalla, "nada se lee antes de tomar el bloqueo");
        escrituraDentro.Should().Equal([true]);
        mediador.Enviados.Single().Should().BeOfType(conDocumento ? typeof(RenovarDocumentoCommand) : typeof(CrearDocumentoCommand));
        publicacionDentro.Should().Equal([false], "la evaluación de Visitas va después del COMMIT");
        mediador.Publicados.Should().Equal([resultado.Valor]);
        senalDentro.Should().Equal([false], "la señal va después del COMMIT");
    }

    [Fact]
    public async Task La_Empresa_propia_no_bloquea_ninguna_asignacion_y_escribe_con_la_lectura_reservada()
    {
        var requisito = Requisito("Seguro de responsabilidad civil", entidad: "Empresa");
        var (handler, mediador, _) = Montar();
        var escrituraDentro = new List<bool>();
        mediador.AlEnviarComando = () => escrituraDentro.Add(_bloqueo.Dentro);

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _propia.Id, SujetoRequerimientoTec.Empresa)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        _bloqueo.Bloqueadas.Should().BeEmpty();
        _bloqueo.LecturasReservadas.Should().Be(1);
        escrituraDentro.Should().Equal([true], "al sustituir se releen los requerimientos dentro de la transacción");
    }

    [Theory]
    [InlineData(true, "clave-de-la-primera")]
    [InlineData(false, "clave-de-la-primera")]
    [InlineData(true, null)]
    [InlineData(false, null)]
    public async Task Un_alta_que_esperaba_a_otra_del_mismo_original_no_crea_un_segundo_vigente(bool deEmpresa, string? archivo)
    {
        var requisito = deEmpresa ? Requisito(_seguro.Nombre, entidad: "Empresa") : Requisito(_formacion.Nombre);
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        var (sujeto, tipo) = deEmpresa ? (_propia.Id, _seguro.Id) : (_asignado.Id, _formacion.Id);
        _bloqueo.MientrasEsperaElOriginal = () => _documentos.ListaDocumentos.Add(deEmpresa
            ? Documento.DeEmpresa(sujeto, tipo, _hoy, VigenciaDocumento.NoCaduca, archivo)
            : Documento.DeTrabajador(sujeto, tipo, _hoy, VigenciaDocumento.NoCaduca, archivo));

        var resultado = await handler.Handle(
            await ComoLaPantallaAsync(mediador, Subida(requisito, sujeto, deEmpresa ? SujetoRequerimientoTec.Empresa : SujetoRequerimientoTec.Trabajador)),
            CancellationToken.None);

        resultado.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado);
        mediador.Enviados.Should().BeEmpty();
        _bloqueo.Originales.Should().Equal([(sujeto, tipo)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_reintento_solo_repite_la_escritura_si_no_consta_el_Id_reservado(bool confirmado)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        Guid reservado = default;
        _bloqueo.EntreIntentos = () =>
        {
            reservado = mediador.IdDevuelto;
            if (confirmado)
                _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
                    _asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.VenceEl(_hoy.AddMonths(1)),
                    "clave-del-pdf", idReservado: reservado));
        };

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        reservado.Should().NotBeEmpty();
        resultado.Valor.Should().Be(reservado);
        mediador.Enviados.Should().HaveCount(confirmado ? 1 : 2);
        mediador.Publicados.Should().Equal([reservado]);
        _senalizador.Senaladas.Should().Equal([reservado]);
    }

    [Fact]
    public async Task Si_el_primer_intento_confirma_y_pierde_la_respuesta_el_reintento_devuelve_su_Documento()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var subida = Subida(requisito, _asignado.Id);
        var (handler, mediador, _) = Montar();
        subida = await ComoLaPantallaAsync(mediador, subida);
        Guid reservado = default;
        mediador.AlEnviarComando = () =>
        {
            reservado = ((CrearDocumentoCommand)mediador.Enviados.Single()).DocumentoIdReservado!.Value;
            _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
                _asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), subida.ArchivoUrl, idReservado: reservado));
            throw new FalloTransitorio();
        };
        _bloqueo.EntreIntentos = () => mediador.AlEnviarComando = null;

        var resultado = await handler.Handle(subida, CancellationToken.None);

        resultado.Valor.Should().Be(reservado, "la clave en uso es la de su propio Documento, no la de otro");
        mediador.Enviados.Should().ContainSingle();
        mediador.Publicados.Should().Equal([reservado]);
        _senalizador.Senaladas.Should().Equal([reservado]);
    }

    [Fact]
    public async Task El_reintento_no_confunde_la_clave_adoptada_por_otro_Documento_con_el_Id_reservado()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var subida = Subida(requisito, _asignado.Id);
        var (handler, mediador, _) = Montar();
        subida = await ComoLaPantallaAsync(mediador, subida);
        _bloqueo.EntreIntentos = () => _documentos.ListaDocumentos.Add(Documento.DeTrabajador(
            _noAsignado.Id, _formacion.Id, _hoy, VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), subida.ArchivoUrl));

        var subir = () => handler.Handle(subida, CancellationToken.None);

        await subir.Should().ThrowAsync<ConfirmacionSubidaTecInciertaException>();
        mediador.Enviados.Should().ContainSingle();
        mediador.Publicados.Should().BeEmpty();
        _senalizador.Senaladas.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_validacion_del_reintento_no_autoriza_borrar_el_PDF_del_primer_intento()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        var rechazo = new FluentValidation.ValidationException("La fecha de emisión no puede ser futura.");
        _bloqueo.EntreIntentos = () => mediador.AlEnviarComando = () => throw rechazo;

        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));
        var subir = () => handler.Handle(subida, CancellationToken.None);

        (await subir.Should().ThrowAsync<ConfirmacionSubidaTecInciertaException>()).Which.InnerException.Should().BeSameAs(rechazo);
        mediador.Enviados.Should().HaveCount(2);
        mediador.Publicados.Should().BeEmpty();
        _senalizador.Senaladas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_COMMIT_falla_tras_escribir_la_subida_falla_y_no_emite_la_senal()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _bloqueo.FalloAlConfirmar = new InvalidOperationException("COMMIT fallido");
        var (handler, mediador, _) = Montar();

        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));
        var subir = () => handler.Handle(subida, CancellationToken.None);

        await subir.Should().ThrowAsync<InvalidOperationException>();
        mediador.Enviados.Should().ContainSingle();
        mediador.Publicados.Should().BeEmpty();
        _senalizador.Senaladas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_sujeto_no_asignado_al_contrato_de_acceso_se_rechaza_sin_escribir()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _noAsignado.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task La_subida_como_en_pantalla_admite_al_asignado_aunque_su_modalidad_no_entre_en_la_mascara()
    {
        // B15b-8: hasta el piloto se pide también al Trabajador por cuenta ajena.
        var requisito = Requisito("Formación en altura", tiposContratacion: (int)TiposContratacion.Extranjero);
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));

        var resultado = await handler.Handle(subida, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
            .Which.TipoDocumentoId.Should().Be(_formacion.Id);
    }

    [Fact]
    public async Task Fuera_de_la_mascara_tambien_se_exige_el_cotejo_del_original_antes_de_escribir()
    {
        var requisito = Requisito("Formación en altura", tiposContratacion: (int)TiposContratacion.Extranjero);
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.OriginalCambiado.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task El_No_aplica_individual_impide_la_subida_del_asignado_incluso_si_esperaba_un_alta()
    {
        var requisito = Requisito("Formación en altura");
        _requisitos[0] = requisito with { NoAplicaSujetoIds = [_asignado.Id] };
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id) with { EsperabaAlta = true }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_dos_Empresas_propias_sin_eleccion_la_Empresa_no_es_sujeto()
    {
        // EP-6: con varias Empresas propias la elección debe constar en el consentimiento.
        var requisito = Requisito("Seguro de responsabilidad civil", entidad: "Empresa");
        _empresas.ListaEmpresas.Add(new Empresa("Montajes Moncayo Norte S.L."));
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _propia.Id, SujetoRequerimientoTec.Empresa), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Trabajador_de_otro_Tenant_TEC_no_es_sujeto_aunque_se_nombre_su_Id()
    {
        var requisito = Requisito("Formación en altura");
        // Asignado en una autorización, pero el filtro de Tenant no lo deja ver: es de otro Tenant TEC.
        var ajeno = Trabajador.DeEmpresa(Guid.NewGuid(), "Pedro", "Sanz", "22222222J");
        Asignar([_asignado, ajeno]);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, ajeno.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_contrato_de_acceso_de_otro_Tenant_TEC_no_sale_de_X2_y_se_rechaza()
    {
        Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        var ajeno = new SubirDocumentoRequerimientoTecCommand(Guid.NewGuid(), _requisitos[0].TipoDocumentoId,
            SujetoRequerimientoTec.Trabajador, _asignado.Id, _hoy, null, "clave-del-pdf", null);

        var resultado = await handler.Handle(ajeno, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_requisito_que_no_esta_en_X2_se_rechaza()
    {
        Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        var inventado = new SubirDocumentoRequerimientoTecCommand(_contrato, Guid.NewGuid(),
            SujetoRequerimientoTec.Trabajador, _asignado.Id, _hoy, null, "clave-del-pdf", null);

        var resultado = await handler.Handle(inventado, CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData("GeneralTec")]
    [InlineData("EspecificoTce")]
    public async Task Sustituir_un_original_de_Centro_que_cubre_un_pedido_mas_amplio_no_cambia_el_destino(string pedido)
    {
        var requisito = Requisito(_formacion.Nombre, ambito: pedido);
        Asignar(_asignado);
        var destino = new DestinatarioDocumento(_tenantTce, _centro);
        var anterior = Documento.DeTrabajador(_asignado.Id, _formacion.Id, _hoy, VigenciaDocumento.NoCaduca,
            "original.pdf", destinatario: destino);
        _documentos.ListaDocumentos.Add(anterior);
        var (handler, mediador, _) = Montar();
        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));
        subida.DestinoVisto.Should().Be(destino);
        var historial = await mediador.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false));
        historial.Single().DestinoPropuesto.Should().Be(destino);
        (await handler.Handle(subida with { DestinoVisto = null }, default)).EsFallido.Should().BeTrue();
        mediador.Enviados.Should().BeEmpty();
        (await handler.Handle(subida, default)).EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>()
            .Which.Id.Should().Be(anterior.Id);
    }

    [Theory]
    [InlineData("EspecificoTce", false)]
    [InlineData("EspecificoCentro", true)]
    public async Task La_subida_conserva_el_destino_mas_restrictivo_y_rechaza_cambios(string ambito, bool porCentro)
    {
        var requisito = Requisito("Formación en altura");
        _requisitos.Add(requisito with { RequisitoId = Guid.NewGuid(), AmbitoDocumento = ambito, CapaPlantilla = "PorRiesgo" });
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();
        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));
        var esperado = new DestinatarioDocumento(_tenantTce, porCentro ? _centro : null);
        subida.DestinoVisto.Should().Be(esperado);

        var ajeno = subida with { DestinoVisto = new DestinatarioDocumento(Guid.NewGuid()) };
        (await handler.Handle(ajeno, default)).Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoEspecifico.Codigo);
        mediador.Enviados.Should().BeEmpty();
        (await handler.Handle(subida, default)).EsExitoso.Should().BeTrue();
        var alta = mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>().Subject;
        alta.DestinoInbound.Should().Be(esperado);
        alta.GeneralConfirmado.Should().BeFalse();
    }

    [Theory]
    [InlineData("EspecificoCentro")]
    [InlineData("Desconocido")]
    [InlineData("")]
    public async Task El_comando_no_convierte_un_destino_de_Centro_o_ambiguo_en_general(string ambito)
    {
        var requisito = Requisito("Formación en altura", ambito: ambito);
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoEspecifico.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_requisito_de_documento_especifico_del_Tenant_TCE_no_se_cubre_con_uno_general()
    {
        var requisito = Requisito("Formación en altura", ambito: "EspecificoTce");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoEspecifico.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_ParticipanteTec_se_deniega_antes_de_leer_nada()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, lector) = Montar(puerta: new PuertaQueNiega());

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        lector.Llamadas.Should().Be(0);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_el_rol_Administrador_se_deniega()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, lector) = Montar(rol: "GestorCae");

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(AutorizacionLecturaAutoridad.SoloAdministrador.Codigo);
        // El rol se comprueba antes de leer X-2: sin él no se consulta nada.
        lector.Llamadas.Should().Be(0);
        mediador.Enviados.Should().BeEmpty();
    }

    /// <summary>Un usuario cuyo rol efectivo cambia mientras dura la subida.</summary>
    private sealed class UsuarioConRolVariable : ICurrentUserService
    {
        private readonly Guid _id = Guid.NewGuid();

        public string Rol { get; set; } = Administrador;

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(_id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(Rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(Rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    /// <summary>La capacidad de quien sube, que puede cambiar mientras dura la subida.</summary>
    private sealed class PuertaVariable : IAutorizacionInbound
    {
        public bool Permite { get; set; } = true;

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(Permite);
    }

    /// <summary>Un montaje en el que se puede retirar a mitad de la subida lo que la permite, y el error que toca en cada caso.</summary>
    private (SubirDocumentoRequerimientoTecCommandHandler Handler, MediadorDePrueba Mediador, Action Retirar, Error Esperado) MontarConRetirada(string retirada)
    {
        var usuario = new UsuarioConRolVariable();
        var puerta = new PuertaVariable();
        var (handler, mediador, _) = Montar(puerta: puerta, usuarioActual: usuario);
        void Retirar()
        {
            if (retirada == "rol")
                usuario.Rol = "GestorCae";
            else if (retirada == "capacidad")
                puerta.Permite = false;
            else
                mediador.ConsultaExcluida = true;
        }
        var esperado = retirada switch
        {
            "rol" => AutorizacionLecturaAutoridad.SoloAdministrador,
            "capacidad" => AutorizacionInboundErrores.SinCapacidad,
            "encargo" => ErroresEncargoAdministracion.ActoExcluido,
            _ => throw new ArgumentOutOfRangeException(nameof(retirada)),
        };
        return (handler, mediador, Retirar, esperado);
    }

    [Theory]
    [InlineData("rol", false)]
    [InlineData("rol", true)]
    [InlineData("capacidad", false)]
    [InlineData("capacidad", true)]
    [InlineData("encargo", false)]
    public async Task Si_el_acceso_cambia_durante_la_espera_el_motivo_es_el_permiso(string retirada, bool sinRequisitos)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var (handler, mediador, retirar, esperado) = MontarConRetirada(retirada);
        var subida = await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id));
        _bloqueo.MientrasEspera = () =>
        {
            retirar();
            if (sinRequisitos)
                _requisitos.Clear();
        };

        var resultado = await handler.Handle(subida, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(esperado);
        mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData("rol")]
    [InlineData("capacidad")]
    [InlineData("encargo")]
    public async Task Si_el_acceso_cambia_antes_del_segundo_cotejo_el_motivo_es_el_permiso(string retirada)
    {
        var (acceso, original, decidir) = PrepararDecisiones("único");
        decidir("sin veredicto");
        var (handler, mediador, retirar, esperado) = MontarConRetirada(retirada);
        var (renovar, repositorio) = RenovacionReal(original);
        mediador.AlRenovar = renovar.Handle;
        var visto = (await mediador.Send(Abrir)).Single().OriginalParaCotejo;
        repositorio.AntesDeBloquear = _ => retirar();

        var resultado = await handler.Handle(Subida(acceso, _asignado.Id) with { Corregir = visto }, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(esperado);
        repositorio.LecturasBloqueadas.Should().Be(1, "control: el primer cotejo se ha superado");
        repositorio.Documentos.Should().ContainSingle("no se crea ninguna versión");
    }

    [Fact]
    public async Task El_certificado_de_aptitud_de_solo_conclusion_es_de_salud_pero_si_se_sube()
    {
        var requisito = Requisito("Certificado de aptitud médica");
        Asignar(_asignado);
        var aptitud = new TipoDocumento("Certificado de aptitud médica", 12, false, 5, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        _tipos.ListaTiposDocumento.Add(aptitud);
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        fila.AdmiteSubida.Should().BeTrue();
        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
            .Which.TipoDocumentoId.Should().Be(aptitud.Id);
    }

    /// <summary>
    /// La aceptación de un certificado de aptitud no llega a la Empresa contratista (la calla la función de veredictos): su fila
    /// no distingue el validado del que espera. Aquí se recorre el que aún no está validado.
    /// </summary>
    [Fact]
    public async Task Sustituir_un_certificado_de_aptitud_a_la_espera_deja_uno_solo_vigente_y_la_fila_sigue_igual()
    {
        var requisito = Requisito("Certificado de aptitud médica");
        Asignar(_asignado);
        var aptitud = new TipoDocumento("Certificado de aptitud médica", null, false, 5, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
        aptitud.EstablecerSoloConclusionAptitud(true);
        _tipos.ListaTiposDocumento.Add(aptitud);
        var original = Documento.DeTrabajador(_asignado.Id, aptitud.Id, _hoy.AddMonths(-2), VigenciaDocumento.VenceEl(_hoy.AddMonths(12)), "clave-original");
        _documentos.ListaDocumentos.Add(original);
        var (handler, mediador, _) = Montar();
        var (renovar, repositorio) = RenovacionReal(original);
        mediador.AlRenovar = renovar.Handle;
        var antes = (await mediador.Send(Abrir)).Should().ContainSingle().Subject;
        antes.Estado.Should().Be(EstadoRequerimientoTecSinVeredicto.PendienteDeValidar, "control");
        antes.OriginalParaCotejo!.DocumentoId.Should().Be(original.Id);

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        original.EstaSustituido.Should().BeTrue();
        var nuevo = repositorio.Documentos.Where(d => !d.EstaSustituido).Should().ContainSingle().Subject;
        nuevo.Id.Should().NotBe(original.Id);
        _documentos.ListaDocumentos.Clear();
        _documentos.ListaDocumentos.AddRange(repositorio.Documentos);
        var despues = (await mediador.Send(Abrir)).Should().ContainSingle().Subject;
        (despues.Estado, despues.AdmiteSubida, despues.DocumentosVigentes, despues.Veredicto)
            .Should().Be((antes.Estado, antes.AdmiteSubida, antes.DocumentosVigentes, antes.Veredicto));
        despues.OriginalParaCotejo!.DocumentoId.Should().Be(nuevo.Id);
    }

    [Fact]
    public async Task Un_tipo_archivado_del_mismo_nombre_no_cuenta_y_se_usa_el_activo()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var archivado = new TipoDocumento("Formación en altura", null, false, 6, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        archivado.Archivar(null);
        _tipos.ListaTiposDocumento.Add(archivado);
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        fila.AdmiteSubida.Should().BeTrue();
        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
            .Which.TipoDocumentoId.Should().Be(_formacion.Id);
    }

    [Fact]
    public async Task Si_el_unico_tipo_del_nombre_esta_archivado_falla_sin_crear_con_el()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _formacion.Archivar(null);
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        fila.AdmiteSubida.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("RequerimientoTec.TipoSinCorrespondencia");
        // El nombre es único por Tenant propietario y un tipo archivado no se desarchiva: no se ofrece crearlo.
        resultado.Error.Mensaje.Should().Contain("archivado").And.NotContain("créalo");
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_tipo_del_mismo_nombre_pero_de_otro_ambito_no_cuenta()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Formación en altura", null, false, 7, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales));
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        fila.AdmiteSubida.Should().BeTrue();
        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
            .Which.TipoDocumentoId.Should().Be(_formacion.Id);
    }

    [Fact]
    public async Task Si_el_unico_tipo_del_nombre_es_de_otro_ambito_no_se_admite_la_subida()
    {
        var requisito = Requisito(_seguro.Nombre);
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        fila.AdmiteSubida.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("RequerimientoTec.TipoSinCorrespondencia");
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task El_mismo_requisito_en_dos_contratos_de_acceso_se_toma_del_contrato_que_se_nombra()
    {
        var requisito = Requisito("Formación en altura");
        // El mismo requisito en otro contrato de acceso, delante y con un ámbito que no se puede subir: si el contrato no
        // contara, se tomaría esta fila y se rechazaría.
        _requisitos.Insert(0, requisito with { ContratoAccesoId = Guid.NewGuid(), AmbitoDocumento = "EspecificoTce" });
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>();
    }

    [Fact]
    public async Task Sin_un_tipo_propio_que_corresponda_falla_sin_buscar_por_parecido()
    {
        var requisito = Requisito("Formacion en altura");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        fila.AdmiteSubida.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("RequerimientoTec.TipoSinCorrespondencia");
        resultado.Error.Mensaje.Should().Contain("Un Administrador puede crearlo en Tipos de documento, con ese mismo nombre y para Trabajador.");
        mediador.Enviados.Should().BeEmpty();
    }

    private TipoDocumento OtroTipo(string nombre, int? meses = null, bool automatico = false)
    {
        var tipo = new TipoDocumento(nombre, meses, automatico, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    [Fact]
    public async Task El_documento_se_crea_con_el_tipo_propio_que_corresponde_aunque_cambien_las_mayusculas()
    {
        var requisito = Requisito("FORMACIÓN EN ALTURA");
        Asignar(_asignado);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
            .Which.TipoDocumentoId.Should().Be(_formacion.Id);
    }

    [Fact]
    public async Task Entre_varios_tipos_que_corresponden_se_crea_con_el_de_nombre_identico()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _tipos.ListaTiposDocumento.Insert(0, new TipoDocumento("FORMACIÓN EN ALTURA", null, false, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales));
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
            .Which.TipoDocumentoId.Should().Be(_formacion.Id);
    }

    [Fact]
    public async Task Con_varios_tipos_que_corresponden_y_ninguno_identico_pide_dejar_uno()
    {
        var requisito = Requisito("formación en altura");
        Asignar(_asignado);
        OtroTipo("FORMACIÓN EN ALTURA");
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        (fila.AdmiteSubida, fila.ProblemaTipoPropio).Should().Be((false, ProblemaTipoPropioTec.NoUtilizable));
        resultado.Error.Codigo.Should().Be("RequerimientoTec.TipoSinCorrespondencia");
        resultado.Error.Mensaje.Should().Contain("2 tipos");
        mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(-2, true)]
    [InlineData(-7, false)]
    public async Task El_original_de_otro_tipo_que_corresponde_se_sustituye_con_la_vigencia_de_su_tipo(int mesesEmision, bool admite)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var otro = OtroTipo("FORMACIÓN EN ALTURA", meses: 6, automatico: true);
        var original = Documento.DeTrabajador(
            _asignado.Id, otro.Id, _hoy.AddMonths(-5), VigenciaDocumento.VenceEl(_hoy.AddMonths(1)), "clave-original");
        _documentos.ListaDocumentos.Add(original);
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(
            await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id) with { FechaEmision = _hoy.AddMonths(mesesEmision) }),
            CancellationToken.None);

        resultado.EsExitoso.Should().Be(admite, resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        if (admite)
            mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<RenovarDocumentoCommand>().Which.Id.Should().Be(original.Id);
        else
            mediador.Enviados.Should().BeEmpty();
        _bloqueo.Originales.Should().Equal(
            new[] { _formacion.Id, otro.Id }.Order().Select(tipo => (_asignado.Id, tipo)),
            "otro requerimiento puede resolver el otro tipo, y los candados se piden siempre en el mismo orden");
    }

    [Theory]
    [InlineData("vigente")]
    [InlineData("rechazado")]
    [InlineData("aceptado vencido")]
    [InlineData("registro sin archivo")]
    public async Task Con_el_original_en_un_tipo_archivado_no_se_ofrece_la_subida_aunque_haya_otro_activo(string caso)
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var archivado = OtroTipo("FORMACIÓN EN ALTURA");
        archivado.Archivar(null);
        var vencido = caso == "aceptado vencido";
        var original = Documento.DeTrabajador(_asignado.Id, archivado.Id, _hoy.AddMonths(-13),
            VigenciaDocumento.VenceEl(vencido ? _hoy.AddDays(-1) : _hoy.AddMonths(1)), caso == "registro sin archivo" ? null : "clave-original");
        _documentos.ListaDocumentos.Add(original);
        var lector = _veredictosCorreccion = new LectorVeredictosTecFalso();
        if (vencido || caso == "rechazado")
            lector.Filas.Add(new VeredictoTecDto(_contrato, original.Id, requisito.TipoDocumentoId,
                vencido ? EstadoVeredictoTec.Aceptada : EstadoVeredictoTec.Rechazada, vencido ? null : CaeManager.Domain.Inbound.EvidenciasInbound.CausaRechazoEvidenciaInbound.Incompleto, null,
                DateTime.UtcNow, original.FechaEmision, original.FechaVencimiento, false));
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), CancellationToken.None);

        (fila.AdmiteSubida, fila.ProblemaTipoPropio).Should().Be((false, ProblemaTipoPropioTec.NoUtilizable));
        fila.OriginalParaCotejo.Should().BeNull();
        if (caso == "vigente")
            fila.PendienteDeValidacion!.DocumentoId.Should().Be(original.Id, "la fila sigue nombrando el documento que espera");
        resultado.Error.Codigo.Should().Be("RequerimientoTec.TipoSinCorrespondencia");
        resultado.Error.Mensaje.Should().Contain("archivado").And.Contain("Soporte TALVEG");
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_el_certificado_de_aptitud_escrito_de_otra_forma_en_el_catalogo_propio_no_se_pide_anadir_otro()
    {
        var requisito = Requisito(TipoDocumento.NombreCertificadoAptitud);
        Asignar(_asignado);
        OtroTipo("CERTIFICADO DE APTITUD MÉDICA");
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        (fila.AdmiteSubida, fila.ProblemaTipoPropio).Should().Be((false, ProblemaTipoPropioTec.NoUtilizable));
        resultado.Error.Codigo.Should().Be("RequerimientoTec.TipoSinCorrespondencia");
        resultado.Error.Mensaje.Should().Contain("escrito de otra forma").And.NotContain("lo añada");
        mediador.Enviados.Should().BeEmpty();
    }

    [Theory]
    [InlineData(TipoDocumento.NombreCertificadoAptitud)]
    [InlineData("CERTIFICADO DE APTITUD MÉDICA")]
    public async Task Una_variante_del_nombre_del_certificado_de_aptitud_no_se_sube(string propio)
    {
        var requisito = Requisito("CERTIFICADO DE APTITUD MÉDICA");
        Asignar(_asignado);
        OtroTipo(propio);
        var (handler, mediador, _) = Montar();

        var fila = (await mediador.Send(new ObtenerRequerimientosTecQuery())).Should().ContainSingle().Subject;
        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        (fila.AdmiteSubida, fila.ProblemaTipoPropio).Should().Be((false, ProblemaTipoPropioTec.NombrePedidoNoValido), "una variante no es ese tipo");
        resultado.Error.Codigo.Should().Be("RequerimientoTec.NombrePedidoNoValido");
        resultado.Error.Mensaje.Should().Contain($"pida el tipo \"{TipoDocumento.NombreCertificadoAptitud}\"")
            .And.Contain("si su catálogo no lo tiene, que escriba a Soporte TALVEG", "el catálogo pudo perderlo");
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_dos_tipos_propios_del_mismo_nombre_falla_en_vez_de_elegir_uno()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Formación en altura", null, false, 3, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales));
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("RequerimientoTec.TipoSinCorrespondencia");
        resultado.Error.Mensaje.Should().Contain("2 tipos");
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_tipo_de_salud_que_el_Tenant_TCE_no_puede_leer_no_se_sube()
    {
        var requisito = Requisito("Informe médico");
        Asignar(_asignado);
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Informe médico", null, false, 4, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud));
        var (handler, mediador, _) = Montar();

        var resultado = await handler.Handle(Subida(requisito, _asignado.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.TipoDeSaludNoLegible.Codigo);
        mediador.Enviados.Should().BeEmpty();
    }

    /// <summary>Pasa por la guarda de servicio real (sin el marcador, DN-2) y después por el handler.</summary>
    private static Task<Result<Guid>> PorLaGuarda(
        SubirDocumentoRequerimientoTecCommandHandler handler, SubirDocumentoRequerimientoTecCommand comando, ICurrentUserService usuario) =>
        // El comando es de Inbound, no de Outbound: el criterio de Outbound no interviene (un proveedor vacío basta).
        new GuardaPorServicioBehavior<SubirDocumentoRequerimientoTecCommand, Result<Guid>>(usuario,
                new CriterioDeOutbound(Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions
                    .BuildServiceProvider(new Microsoft.Extensions.DependencyInjection.ServiceCollection())))
            .Handle(comando, _ => handler.Handle(comando, CancellationToken.None), CancellationToken.None);

    [Fact]
    public async Task El_Administrador_del_Operador_CAE_externo_con_papel_Outbound_y_ParticipanteTec_sube_el_documento()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var usuario = new UsuarioConPapel(PapelActivo.Outbound);
        var (handler, mediador, _) = Montar(usuarioActual: usuario);

        var resultado = await PorLaGuarda(handler, await ComoLaPantallaAsync(mediador, Subida(requisito, _asignado.Id)), usuario);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : string.Empty);
        mediador.Enviados.Should().ContainSingle().Which.Should().BeOfType<CrearDocumentoCommand>()
            .Which.TrabajadorId.Should().Be(_asignado.Id);
    }

    [Fact]
    public async Task Con_papel_Outbound_pero_sin_ser_participante_del_Tenant_TEC_se_deniega_sin_leer_ni_escribir()
    {
        var requisito = Requisito("Formación en altura");
        Asignar(_asignado);
        var usuario = new UsuarioConPapel(PapelActivo.Outbound);
        var (handler, mediador, lector) = Montar(puerta: new PuertaQueNiega(), usuarioActual: usuario);

        var resultado = await PorLaGuarda(handler, Subida(requisito, _asignado.Id), usuario);

        resultado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
        lector.Llamadas.Should().Be(0);
        mediador.Enviados.Should().BeEmpty();
    }

    [Fact]
    public void El_comando_es_del_lado_del_Tenant_TEC_sin_marcador_Inbound_y_su_error_no_nombra_a_ningun_Gestor_CAE()
    {
        // DN-2, como sus cuatro hermanos de ParticipanteTec: con el marcador, la guarda negaría el papel Outbound.
        typeof(IComandoInbound).IsAssignableFrom(typeof(SubirDocumentoRequerimientoTecCommand)).Should().BeFalse();
        foreach (var error in new[]
                 {
                     SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado, SubirDocumentoRequerimientoTecErrores.RequisitoEspecifico,
                     SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado, SubirDocumentoRequerimientoTecErrores.TipoDeSaludNoLegible,
                 })
        {
            error.Mensaje.Should().NotContain("Gestor");
            // Quien lee no es «el Cliente»: es la Empresa que pide el documento.
            error.Mensaje.Should().NotContain("Cliente");
        }
    }
}
