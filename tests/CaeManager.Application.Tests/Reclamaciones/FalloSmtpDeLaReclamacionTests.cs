using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Application.Tests.Dashboard;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Reclamaciones;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.Reclamaciones;

/// <summary>
/// Por el camino sin Conexión Microsoft 365 la reclamación sale por
/// <see cref="IEmailService"/>, que devuelve <see cref="Result"/> en vez de
/// lanzar. Antes el resultado se ignoraba: con el SMTP caído, la reclamación
/// quedaba registrada en el historial y la UI la daba por enviada sin que
/// nadie la hubiera recibido.
///
/// <para>
/// Contrato: si ningún destinatario la recibe, no se registra nada y el
/// resultado es un fallo (igual que el camino con buzón conectado). Si solo
/// algunos la reciben, el historial registra a esos —un correo entregado no
/// se deshace— y el resultado sigue siendo un fallo que nombra a los demás,
/// para que la UI no lo pinte como enviado del todo.
/// </para>
/// </summary>
public class FalloSmtpDeLaReclamacionTests
{
    private const string Contacto = "contacto@refrielectric.example";
    private const string Prl = "prl@refrielectric.example";

    private sealed record Entorno(
        RegistroEnvioReclamacionService Servicio,
        ReclamacionDocumentalRepositorioQueCaptura Repositorio,
        UnitOfWorkFalso UnitOfWork);

    private static Entorno Construir(params string[] destinatariosQueFallan) =>
        Construir(new EmailServiceQueFallaPara(destinatariosQueFallan));

    private static Entorno Construir(IEmailService emailService)
    {
        var repositorio = new ReclamacionDocumentalRepositorioQueCaptura();
        var unitOfWork = new UnitOfWorkFalso();

        var servicio = new RegistroEnvioReclamacionService(
            new IntegracionesQueryContextFalso(),
            emailService,
            repositorio,
            new CurrentUserServiceFalso(Guid.NewGuid()),
            new CorreoDelActorRealFalso(),
            new MediatorSinUsoFalso(),
            NullLogger<RegistroEnvioReclamacionService>.Instance,
            unitOfWork,
            new EnvioReclamacionRepositorioFalso(),
            new DescarteCambiosPendientesFalso(),
            new(new Comunicaciones.RegistroExportacionFalso(), new ActorAuditoriaFijoFalso(), new TenantActualFijoFalso()));

        return new Entorno(servicio, repositorio, unitOfWork);
    }

    private static Task<Result> Enviar(Entorno entorno, params string[] destinatarios) =>
        entorno.Servicio.EnviarYRegistrarAsync(
            new TitularReclamacion(Guid.NewGuid(), "Refrielectric SL", AmbitoAplicacion.Empresa),
            [Guid.NewGuid()],
            destinatarios,
            "Documentación pendiente",
            "<p>Nos faltan los EPI.</p>",
            CancellationToken.None);

    [Fact]
    public async Task Si_el_SMTP_falla_la_reclamacion_no_se_registra_y_el_resultado_es_un_fallo()
    {
        var entorno = Construir(Contacto);

        var resultado = await Enviar(entorno, Contacto);

        resultado.EsFallido.Should().BeTrue("nadie recibió la reclamación; darla por enviada engaña al Gestor CAE");
        resultado.Error.Codigo.Should().Be("Reclamacion.EnvioFallido");
        entorno.Repositorio.Agregadas.Should().BeEmpty();
        entorno.UnitOfWork.VecesGuardado.Should().Be(1, "solo el registro previo del envío, guardado antes del correo; la reclamación no");
    }

    [Fact]
    public async Task Si_fallan_todos_los_destinatarios_no_se_registra_nada()
    {
        var entorno = Construir(Contacto, Prl);

        var resultado = await Enviar(entorno, Contacto, Prl);

        resultado.Error.Codigo.Should().Be("Reclamacion.EnvioFallido");
        entorno.Repositorio.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_falla_uno_de_varios_se_registra_solo_a_quien_la_recibio_y_se_avisa_del_que_fallo()
    {
        var entorno = Construir(Prl);

        var resultado = await Enviar(entorno, Contacto, Prl);

        resultado.EsFallido.Should().BeTrue("la UI no puede pintar como enviada del todo una reclamación que no llegó a alguien");
        resultado.Error.Codigo.Should().Be("Reclamacion.EnvioParcial");
        resultado.Error.Mensaje.Should().Contain(Prl).And.Contain(Contacto);
        entorno.Repositorio.Agregadas.Should().ContainSingle()
            .Which.DestinatarioEmail.Should().Be(Contacto, "el historial cuenta lo que pasó: solo Contacto la recibió");
        entorno.UnitOfWork.VecesGuardado.Should().Be(3, "registro previo, la entrega a Contacto en cuanto salió y la reclamación");
    }

    [Fact]
    public async Task Si_el_SMTP_entrega_a_todos_se_registra_a_todos_y_el_resultado_es_exito()
    {
        var entorno = Construir();

        var resultado = await Enviar(entorno, Contacto, Prl);

        resultado.EsExitoso.Should().BeTrue();
        entorno.Repositorio.Agregadas.Should().ContainSingle()
            .Which.DestinatarioEmail.Should().Be($"{Contacto}; {Prl}");
    }

    [Fact]
    public async Task Una_excepcion_del_transporte_con_un_solo_destinatario_no_registra_nada_y_es_un_fallo_de_envio()
    {
        var entorno = Construir(new EmailServiceQueLanzaPara([Contacto]));

        var resultado = await Enviar(entorno, Contacto);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Reclamacion.EnvioFallido");
        entorno.Repositorio.Agregadas.Should().BeEmpty();
        entorno.UnitOfWork.VecesGuardado.Should().Be(1, "solo el registro previo del envío, guardado antes del correo; la reclamación no");
    }

    [Fact]
    public async Task Una_excepcion_con_el_primer_correo_ya_entregado_registra_al_primero_y_avisa_del_segundo()
    {
        // Antes la excepción subía entera: el primer correo había salido y no quedaba ningún registro de ello.
        var entorno = Construir(new EmailServiceQueLanzaPara([Prl]));

        var resultado = await Enviar(entorno, Contacto, Prl);

        resultado.EsFallido.Should().BeTrue("no llegó a todos y la UI no puede darla por enviada");
        resultado.Error.Codigo.Should().Be("Reclamacion.EnvioParcial");
        resultado.Error.Mensaje.Should().Contain(Prl);
        entorno.Repositorio.Agregadas.Should().ContainSingle()
            .Which.DestinatarioEmail.Should().Be(Contacto);
        entorno.UnitOfWork.VecesGuardado.Should().Be(3, "registro previo, la entrega a Contacto en cuanto salió y la reclamación");
    }

    [Theory]
    [InlineData("Email.ErrorRed", true)]
    [InlineData("Email.ErrorApi", false)]
    [InlineData(FalloCorreoSinEnvio.SinConexion, false)]
    public async Task Baja_tras_fallo_de_SMTP_sin_entregas_solo_deja_duda_si_pudo_salir(string codigo, bool incierto)
    {
        var usuario = Guid.NewGuid();
        var registro = new RegistroExportacionFalso();
        var envios = new EnvioReclamacionRepositorioFalso();
        var correo = new FalloDeEntrega(codigo);
        var repositorio = new ReclamacionDocumentalRepositorioQueCaptura();
        var unidad = new UnitOfWorkFalso();
        using var servicios = new ServiceCollection()
            .AddSingleton<IRegistroAccesoDatoSensibleRepository>(registro)
            .AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuario)))
            .AddSingleton<ITenantActual>(new TenantActualFijoFalso())
            .AddSingleton<RegistroSalidaAceptada>()
            .BuildServiceProvider();
        var servicio = ActivatorUtilities.CreateInstance<RegistroEnvioReclamacionService>(servicios,
            new IntegracionesQueryContextFalso(), correo, repositorio, new CurrentUserServiceFalso(usuario),
            new CorreoDelActorRealFalso(), new MediatorSinUsoFalso(), NullLogger<RegistroEnvioReclamacionService>.Instance,
            unidad, envios, new DescarteCambiosPendientesFalso());

        var inicio = DateTime.UtcNow;
        var resultado = await Enviar(new Entorno(servicio, repositorio, unidad), Contacto);

        resultado.EsFallido.Should().BeTrue();
        repositorio.Agregadas.Should().BeEmpty();
        var envio = envios.Envios.Should().ContainSingle().Which;
        envio.Entregados.Should().BeEmpty();
        await ActividadEntreSalidaYRegistroTests.ComprobarSalidaAsync(registro.Aceptaciones, null, envio.Id, incierto, inicio, correo.Entrega);
        if (incierto)
        {
            var salida = registro.Aceptaciones.Should().ContainSingle().Which;
            salida.Accion.Should().Be("SalidaSinConfirmar");
            salida.ActorRealUsuarioId.Should().Be(usuario);
            salida.DatosDespues.Should().Contain(envio.Id.ToString()).And.NotContain(Contacto);
        }
        else
            registro.Aceptaciones.Should().BeEmpty();
    }

    private sealed class FalloDeEntrega(string codigo) : IEmailService
    {
        public DateTime Entrega { get; private set; }

        public Task<Result> EnviarAsync(
            string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo,
            string? responderA = null, CancellationToken cancellationToken = default)
        {
            Entrega = DateTime.UtcNow;
            return Task.FromResult(Result.Fallo(Error.Crear(codigo, "Fallo SMTP.")));
        }
    }

    private sealed class EmailServiceQueLanzaPara(IReadOnlyCollection<string> destinatariosQueLanzan) : IEmailService
    {
        public Task<Result> EnviarAsync(
            string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo,
            string? responderA = null, CancellationToken cancellationToken = default) =>
            destinatariosQueLanzan.Contains(destinatarioEmail)
                ? throw new FormatException("Dirección mal formada.")
                : Task.FromResult(Result.Exito());
    }

    private sealed class EmailServiceQueFallaPara(IReadOnlyCollection<string> destinatariosQueFallan) : IEmailService
    {
        public Task<Result> EnviarAsync(
            string destinatarioEmail, string asunto, string cuerpoHtml, TipoAvisoCorreo tipo,
            string? responderA = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(destinatariosQueFallan.Contains(destinatarioEmail)
                ? Result.Fallo(Error.Crear("Correo.EnvioFallido", "SMTP no disponible."))
                : Result.Exito());
    }

    private sealed class ReclamacionDocumentalRepositorioQueCaptura : IReclamacionDocumentalRepository
    {
        public List<ReclamacionDocumental> Agregadas { get; } = [];

        public void Agregar(ReclamacionDocumental reclamacion) => Agregadas.Add(reclamacion);
    }

    private sealed class CorreoDelActorRealFalso : ICorreoDelActorReal
    {
        public Task<string?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("marta@arcosspa.example");
    }

    /// <summary>Sin Conexión no se despacha nada por el mediador: cualquier uso revienta.</summary>
    private sealed class MediatorSinUsoFalso : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
