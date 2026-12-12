using CaeManager.Application.Common;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.InformacionDelCentro;
using CaeManager.Web.Features.Inbound.InformacionDelCentro.Recursos;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>
/// El adaptador de «Información del Centro» (B-29, PR 3): de <see cref="InformacionCentroDto"/> a lo que pinta la pantalla, con los
/// textos de la maqueta y el recorte del 2026-12-10, y de la pantalla a los dos Commands de publicación.
/// </summary>
public class InformacionDelCentroConBackendTests
{
    private static readonly Guid Documento = Guid.NewGuid();
    private static readonly Guid Centro = Guid.NewGuid();
    private static readonly Guid Token = Guid.NewGuid();

    private static ValueTask<ReservaMemoriaDocumentos> ReservarAsync(byte[] pdf) =>
        new PresupuestoMemoriaDocumentos(Microsoft.Extensions.Options.Options.Create(new OpcionesPresupuestoMemoriaDocumentos()),
            TimeProvider.System).ReservarAsync(FlujoConReservaDeGuardado.Pico(pdf.Length));

    private sealed class MediadorFalso : IMediator
    {
        public IReadOnlyList<InformacionCentroDto> Documentos { get; init; } = [];
        public Result<Guid> Respuesta { get; init; } = Result.Exito(Guid.NewGuid());
        public Exception? Excepcion { get; init; }
        public bool PuedePublicar { get; init; } = true;
        public List<object> Peticiones { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Peticiones.Add(request);
            if (Excepcion is not null)
                throw Excepcion;
            return Task.FromResult((TResponse)(request switch
            {
                ObtenerInformacionCentroQuery => (object)Documentos,
                ObtenerCentrosParaPublicarInformacionQuery => PuedePublicar
                    ? (IReadOnlyList<CentroParaPublicarInformacionDto>)[new(Guid.NewGuid(), "Planta Zaragoza Norte"), new(Guid.NewGuid(), "Almacén Sur")]
                    : null!,
                PublicarInformacionCentroCommand or PublicarVersionInformacionCentroCommand => Respuesta,
                _ => throw new NotSupportedException(request.GetType().Name),
            }));
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    private static InformacionDelCentroConBackend Adaptador(MediadorFalso mediador)
    {
        var servicios = new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider();
        return new(mediador, servicios.GetRequiredService<IStringLocalizer<TextosContratosAcceso>>(),
            servicios.GetRequiredService<IStringLocalizer<TextosInformacionDelCentro>>());
    }

    private static VersionInformacionCentroDto Version(int numero, string? cambio, DateTime publicada) =>
        new(Guid.NewGuid(), numero, "normas.pdf", new string('a', 64), cambio, publicada, DateOnly.FromDateTime(publicada).AddDays(7), null);

    private static AcuseEmpresaContratistaDto Acuse(
        string? empresa, bool esperada, DateTime? acusado = null, string? nombre = null, string? cargo = null) =>
        new(Guid.NewGuid(), empresa, esperada, acusado, nombre, cargo, false);

    private static InformacionCentroDto Dto(
        ModalidadAcuseInformacion modalidad, IReadOnlyList<VersionInformacionCentroDto> versiones, params AcuseEmpresaContratistaDto[] acuses) =>
        new(Documento, Centro, "Planta Zaragoza Norte", "Normas de seguridad del Centro", TipoInformacionCentro.InstruccionesTitular,
            modalidad, Token, versiones[0], versiones, acuses);

    [Fact]
    public async Task Mapea_la_vigente_el_historial_y_solo_las_Empresas_a_las_que_se_pide_el_acuse()
    {
        var v2 = Version(2, "Nuevo punto de encuentro", new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc));
        var v1 = Version(1, null, new DateTime(2026, 1, 15, 9, 0, 0, DateTimeKind.Utc));
        var mediador = new MediadorFalso
        {
            Documentos = [Dto(ModalidadAcuseInformacion.Firmado, [v2, v1],
                Acuse("Montajes Moncayo S.L.", true, new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc), "Jorge Royo", "gerente"),
                Acuse("Electro Aragón S.L.", true),
                Acuse("Antigua S.A.", false, new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc), "Ana", "jefa"))],
        };

        var documentos = await Adaptador(mediador).ListarAsync(Centro);

        var d = documentos!.Single();
        mediador.Peticiones.OfType<ObtenerInformacionCentroQuery>().Single().CentroId.Should().Be(Centro);
        d.Tipo.Should().Be("Otra instrucción", "InstruccionesTitular se etiqueta como «Otra instrucción» (decisión del 2026-12-10)");
        d.Version.Should().Be("v2");
        d.Numero.Should().Be(2);
        d.VersionNueva.Should().Be("v3");
        d.Token.Should().Be(Token);
        d.Fecha.Should().Be(new DateOnly(2026, 12, 2));
        d.Versiones.Select(v => (v.Version, v.Cambio)).Should().Equal(("v2", "Nuevo punto de encuentro"), ("v1", "Primera versión"));
        d.Versiones.Select(v => v.Id).Should().Equal([v2.Id, v1.Id], "el aviso reconoce la versión publicada por su Id");
        d.Empresas.Select(e => e.Empresa).Should().Equal(["Electro Aragón S.L.", "Montajes Moncayo S.L."],
            "solo cuentan las Esperadas, con las pendientes primero");
        d.Empresas[0].Should().Be(new AcuseEmpresaContratista("Electro Aragón S.L.", false, "Acuse pendiente · vence el 09/12/2026",
            "No consta nombre ni cargo"));
        d.Empresas[1].Should().Be(new AcuseEmpresaContratista("Montajes Moncayo S.L.", true, "Firmado 03/12/2026",
            "Firmó Jorge Royo, gerente · 03/12/2026"));
        d.Pendiente.Should().BeTrue();
    }

    [Fact]
    public async Task En_la_v1_la_pendiente_dice_sin_leer_y_una_lectura_sin_nombre_no_inventa_quien()
    {
        var mediador = new MediadorFalso
        {
            Documentos = [Dto(ModalidadAcuseInformacion.Leido, [Version(1, null, new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc))],
                Acuse(null, true),
                Acuse("Montajes Moncayo S.L.", true, new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc)))],
        };

        var d = (await Adaptador(mediador).ListarAsync(null))!.Single();

        d.Modalidad.Should().Be(ModalidadInformacion.Leido);
        d.Empresas[0].Should().Be(new AcuseEmpresaContratista("Empresa no disponible", false, "Sin leer", "No consta nombre ni cargo"));
        d.Empresas[1].Should().Be(new AcuseEmpresaContratista("Montajes Moncayo S.L.", true, "Leído 04/12/2026", string.Empty));
    }

    [Fact]
    public async Task Si_la_lectura_falla_devuelve_null()
    {
        var adaptador = Adaptador(new MediadorFalso { Excepcion = new InvalidOperationException("base caída") });

        (await adaptador.ListarAsync(null)).Should().BeNull();
        (await adaptador.CentrosAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Los_Centros_salen_de_una_peticion_de_Inbound_ordenados_por_nombre()
    {
        var mediador = new MediadorFalso();

        var centros = await Adaptador(mediador).CentrosAsync();

        centros!.PuedePublicar.Should().BeTrue();
        centros.Centros.Select(c => c.Nombre).Should().Equal("Almacén Sur", "Planta Zaragoza Norte");
        // La frontera: con papel Inbound, el alcance de gestión solo existe dentro de una petición de Inbound (Codex, ronda 1);
        // el selector del Núcleo corre fuera y no da Centros al Gestor CAE de un Operador CAE externo.
        var peticion = mediador.Peticiones.Should().ContainSingle().Which;
        peticion.Should().BeOfType<ObtenerCentrosParaPublicarInformacionQuery>();
        CaeManager.Application.Common.AmbitoPeticionInbound.EsDeInbound(peticion.GetType()).Should().BeTrue();
    }

    [Fact]
    public async Task Sin_la_capacidad_de_publicar_no_hay_publicacion()
    {
        var centros = await Adaptador(new MediadorFalso { PuedePublicar = false }).CentrosAsync();

        centros.Should().Be(CentrosParaPublicar.SinPublicacion);
    }

    [Theory]
    [InlineData(TipoInformacion.InformacionRiesgos, TipoInformacionCentro.InformacionRiesgos)]
    [InlineData(TipoInformacion.MedidasEmergencia, TipoInformacionCentro.MedidasEmergencia)]
    [InlineData(TipoInformacion.OtraInstruccion, TipoInformacionCentro.InstruccionesTitular)]
    public async Task Publicar_envia_el_Command_con_el_tipo_del_dominio_y_el_nombre_recortado(TipoInformacion tipo, TipoInformacionCentro esperado)
    {
        var id = Guid.NewGuid();
        var mediador = new MediadorFalso { Respuesta = Result.Exito(id) };
        byte[] pdf = [1, 2, 3];

        using var reserva = await ReservarAsync(pdf);
        var resultado = await Adaptador(mediador).PublicarAsync(Centro, "  Plan  ", tipo, ModalidadInformacion.Leido,
            new ArchivoInformacion(pdf, "plan.pdf", reserva));

        resultado.Should().Be(ResultadoPublicacion.Publicada(id));
        var comando = mediador.Peticiones.OfType<PublicarInformacionCentroCommand>().Single();
        comando.ReservaGuardado.Should().BeSameAs(reserva);
        comando.Should().BeEquivalentTo(new PublicarInformacionCentroCommand(Centro, "Plan", esperado, ModalidadAcuseInformacion.Leido, pdf, "plan.pdf", reserva));
    }

    [Fact]
    public async Task Publicar_una_version_envia_el_token_visto_y_traduce_un_rechazo_a_su_mensaje()
    {
        var mediador = new MediadorFalso { Respuesta = Result.Fallo<Guid>(Error.Crear("conflicto", "Alguien ha cambiado el documento.")) };
        byte[] pdf = [4, 5];

        using var reserva = await ReservarAsync(pdf);
        var resultado = await Adaptador(mediador).PublicarVersionAsync(Documento, Token, new ArchivoInformacion(pdf, "v2.pdf", reserva), " Salidas ");

        resultado.Exito.Should().BeFalse();
        resultado.Error.Should().Be("Alguien ha cambiado el documento.");
        var comando = mediador.Peticiones.OfType<PublicarVersionInformacionCentroCommand>().Single();
        comando.ReservaGuardado.Should().BeSameAs(reserva);
        comando.Should().BeEquivalentTo(new PublicarVersionInformacionCentroCommand(Documento, pdf, "v2.pdf", "Salidas", Token, reserva));
    }

    [Fact]
    public async Task Publicar_version_devuelve_el_Id_de_la_version_creada()
    {
        var id = Guid.NewGuid();
        var adaptador = Adaptador(new MediadorFalso { Respuesta = Result.Exito(id) });
        using var reserva = await ReservarAsync([1]);
        var resultado = await adaptador.PublicarVersionAsync(Documento, Token, new ArchivoInformacion([1], "v2.pdf", reserva), "Salidas");
        resultado.Should().Be(ResultadoPublicacion.Publicada(id));
    }

    [Fact]
    public async Task Una_excepcion_al_publicar_da_el_error_generico()
    {
        var adaptador = Adaptador(new MediadorFalso { Excepcion = new FluentValidation.ValidationException("no válido") });

        using var reserva = await ReservarAsync([1]);
        var resultado = await adaptador.PublicarAsync(Centro, "Plan", TipoInformacion.InformacionRiesgos, ModalidadInformacion.Firmado,
            new ArchivoInformacion([1], "plan.pdf", reserva));

        resultado.Error.Should().Be("No pudimos guardar los cambios. Intenta nuevamente en unos segundos.");
    }

    [Fact]
    public async Task La_saturacion_de_memoria_se_dice_como_tal()
    {
        var adaptador = Adaptador(new MediadorFalso { Excepcion = new CaeManager.Application.Common.PresupuestoMemoriaAgotadoException() });

        using var reserva = await ReservarAsync([1]);
        var resultado = await adaptador.PublicarVersionAsync(Documento, Token, new ArchivoInformacion([1], "v2.pdf", reserva), "Salidas");

        resultado.Error.Should().Be(CaeManager.Application.Common.PresupuestoMemoriaAgotadoException.MensajeUsuario);
    }
}
