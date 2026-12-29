using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Application.Tests.DocumentosIa;

/// <summary>
/// Qué llamadas al router ocupan una lectura de pago: se reserva antes de llamar al proveedor, sin cupo no se le llama, y lo que
/// queda escrito dice si contó. Los topes en sí, con dos peticiones a la vez, los mide la base de datos
/// (<c>ReservaLecturasIaBajoRuntimeTests</c>).
/// </summary>
public class LecturasDePagoDelRouterTests
{
    private static readonly byte[] Archivo = [1, 2, 3];

    private readonly AuditoriaExtraccionIaRepositorioFalso _auditoria = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly ExtraccionIaCacheRepositorioFalso _cache = new();
    private readonly ReservaLecturasIaFalsa _reservas;
    private readonly Guid _documentoId = Guid.NewGuid();
    private ClasificadorDocumentoServiceFalso? _clasificador;

    public LecturasDePagoDelRouterTests() => _reservas = new ReservaLecturasIaFalsa(_auditoria);

    [Theory]
    [InlineData(TipoContenidoDocumento.Digital)]
    [InlineData(TipoContenidoDocumento.Escaneado)]
    [InlineData(TipoContenidoDocumento.Imagen)]
    [InlineData(TipoContenidoDocumento.Mixto)]
    public async Task Sin_lecturas_disponibles_no_se_llama_al_proveedor(TipoContenidoDocumento tipo)
    {
        _reservas.Limite = LimitesLecturasIa.DelTenant();
        var proveedor = Proveedor();

        var resultado = await LeerAsync(Router(tipo, proveedor));

        resultado.Error.Codigo.Should().Be(LimitesLecturasIa.CodigoTenant);
        proveedor.VecesLlamadoParaTexto.Should().Be(0);
        proveedor.VecesLlamadoParaEstructurado.Should().Be(0);
        _auditoria.Auditorias.Should().BeEmpty();
    }

    [Theory]
    [InlineData(TipoContenidoDocumento.Digital)]
    [InlineData(TipoContenidoDocumento.Escaneado)]
    [InlineData(TipoContenidoDocumento.Mixto)]
    public async Task Una_lectura_reserva_una_vez_y_completa_esa_misma_fila(TipoContenidoDocumento tipo)
    {
        var resultado = await LeerAsync(Router(tipo, Proveedor()));

        _reservas.Reservas.Should().Be(1);
        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        resultado.Valor.AuditoriaId.Should().Be(lectura.Id);
        lectura.ProveedorCodigo.Should().Be("anthropic");
        lectura.DocumentoId.Should().Be(_documentoId);
        Cuenta(lectura).Should().BeTrue();
    }

    [Fact]
    public async Task Lo_que_sale_de_la_cache_no_necesita_cupo()
    {
        var router = Router(TipoContenidoDocumento.Digital, Proveedor());
        await LeerAsync(router);
        _reservas.Limite = LimitesLecturasIa.DelTenant();

        var resultado = await LeerAsync(router);

        _reservas.Reservas.Should().Be(1);
        var deLaCache = _auditoria.Auditorias.Single(a => a.ProveedorCodigo == AuditoriaExtraccionIa.ProveedorCache);
        Cuenta(deLaCache).Should().BeFalse();
        resultado.Valor.AuditoriaId.Should().Be(deLaCache.Id, "no la de quien la dejó en la caché");
    }

    [Theory]
    [InlineData(TipoContenidoDocumento.Digital, "DocumentAIProvider.NoProcesada", false)]
    [InlineData(TipoContenidoDocumento.Digital, "DocumentAIProvider.NoConfigurado", false)]
    [InlineData(TipoContenidoDocumento.Digital, "DocumentAIProvider.TiempoAgotado", true)]
    [InlineData(TipoContenidoDocumento.Digital, "DocumentAIProvider.ErrorApi", true)]
    [InlineData(TipoContenidoDocumento.Escaneado, "DocumentAIProvider.NoProcesada", false)]
    [InlineData(TipoContenidoDocumento.Escaneado, "DocumentAIProvider.TiempoAgotado", true)]
    public async Task Un_fallo_cuenta_salvo_que_conste_que_no_se_cobro(TipoContenidoDocumento tipo, string codigo, bool cuenta)
    {
        var error = Error.Crear(codigo, "Fallo controlado");
        var proveedor = Proveedor(
            tipo == TipoContenidoDocumento.Digital ? null : Result.Fallo<TextoExtraccionDto>(error),
            Result.Fallo<ExtraccionEstructuradaDto>(error));

        (await LeerAsync(Router(tipo, proveedor))).Error.Codigo.Should().Be(codigo);

        Cuenta(_auditoria.Auditorias.Should().ContainSingle().Subject).Should().Be(cuenta);
    }

    /// <summary>La segunda página falla sin cobrarse, pero la primera ya se pagó.</summary>
    [Fact]
    public async Task Un_OCR_que_falla_a_medias_deja_lo_pagado_y_cuenta()
    {
        var paginas = 0;
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades, textoPorNombreArchivo: _ => ++paginas == 1
            ? Result.Exito(new TextoExtraccionDto("página leída", CosteEstimado: 0.01m))
            : Result.Fallo<TextoExtraccionDto>(Error.Crear("DocumentAIProvider.NoProcesada", "Fallo controlado")));

        (await LeerAsync(Router(TipoContenidoDocumento.Escaneado, proveedor, paginas: 8))).EsFallido.Should().BeTrue();

        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.CosteEstimadoOcr.Should().Be(0.01m);
        lectura.ProveedoresInvocados.Should().Be("anthropic");
        Cuenta(lectura).Should().BeTrue();
    }

    [Fact]
    public async Task Una_lectura_interrumpida_sigue_contando()
    {
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades, alExtraerTexto: () => throw new OperationCanceledException());

        await Router(TipoContenidoDocumento.Escaneado, proveedor).Invoking(LeerAsync).Should().ThrowAsync<OperationCanceledException>();

        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.ProveedorCodigo.Should().Be(AuditoriaExtraccionIa.ProveedorReserva);
        Cuenta(lectura).Should().BeTrue();
    }

    /// <summary>Leer el texto digital va antes de reservar: lo que falla ahí queda auditado, pero no gasta una lectura del cupo.</summary>
    [Theory]
    [InlineData(TipoContenidoDocumento.Digital)]
    [InlineData(TipoContenidoDocumento.Mixto)]
    public async Task Un_PDF_cuyo_texto_no_se_puede_leer_no_gasta_una_lectura(TipoContenidoDocumento tipo)
    {
        var proveedor = Proveedor();
        var router = Router(tipo, proveedor, texto: Result.Fallo<IReadOnlyList<string>>(ErroresLecturaPdf.DelLimite()));

        (await LeerAsync(router)).Error.Codigo.Should().Be(ErroresLecturaPdf.LimiteSuperado);

        _reservas.Reservas.Should().Be(0);
        Cuenta(_auditoria.Auditorias.Should().ContainSingle().Subject).Should().BeFalse();
        proveedor.VecesLlamadoParaTexto.Should().Be(0);
        proveedor.VecesLlamadoParaEstructurado.Should().Be(0);
    }

    /// <summary>Con una página menos podría faltar justo la que dice «No apto»: no se paga por esa lectura ni se devuelve nada.</summary>
    [Theory]
    [InlineData(TipoContenidoDocumento.Digital)]
    [InlineData(TipoContenidoDocumento.Mixto)]
    public async Task Un_texto_con_menos_paginas_que_el_documento_no_se_da_por_leido(TipoContenidoDocumento tipo)
    {
        var proveedor = Proveedor();
        var router = Router(tipo, proveedor, paginas: 3, texto: Result.Exito<IReadOnlyList<string>>(["texto digital", "texto digital"]));

        (await LeerAsync(router)).Error.Codigo.Should().Be(ErroresLecturaPdf.PaginasIncompletas);

        _reservas.Reservas.Should().Be(0);
        proveedor.VecesLlamadoParaTexto.Should().Be(0);
        proveedor.VecesLlamadoParaEstructurado.Should().Be(0);
    }

    /// <summary>El análisis se aplaza y vuelve: abrir el PDF en cada vuelta ocuparía el turno para no usarlo.</summary>
    [Theory]
    [InlineData(TipoContenidoDocumento.Digital)]
    [InlineData(TipoContenidoDocumento.Mixto)]
    [InlineData(TipoContenidoDocumento.Escaneado)]
    public async Task Sin_lecturas_disponibles_no_se_abre_el_PDF(TipoContenidoDocumento tipo)
    {
        _reservas.Limite = LimitesLecturasIa.DelTenant();
        var extractor = new ExtractorTextoDigitalServiceFalso(Result.Exito<IReadOnlyList<string>>(["texto digital", "texto digital"]));

        (await LeerAsync(Router(tipo, Proveedor(), extractor: extractor))).Error.Codigo.Should().Be(LimitesLecturasIa.CodigoTenant);

        _clasificador!.Clasificaciones.Should().Be(0);
        extractor.Lecturas.Should().Be(0);
    }

    [Fact]
    public async Task Una_interrupcion_del_proveedor_conserva_el_gasto_ya_conocido()
    {
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades, textoPorNombreArchivo: n =>
            n.EndsWith("1.png", StringComparison.Ordinal)
                ? Result.Exito(new TextoExtraccionDto("página leída", CosteEstimado: 0.01m))
                : throw new OperationCanceledException());

        await Router(TipoContenidoDocumento.Escaneado, proveedor, paginas: 8)
            .Invoking(LeerAsync).Should().ThrowAsync<OperationCanceledException>();

        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.ProveedorCodigo.Should().Be(AuditoriaExtraccionIa.ProveedorNinguno, "la fila queda cerrada");
        lectura.CosteEstimadoOcr.Should().Be(0.01m);
        Cuenta(lectura).Should().BeTrue();
    }

    [Fact]
    public async Task Una_interrupcion_conserva_tambien_el_gasto_que_solo_es_de_estructuracion()
    {
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades, estructuradoPorTexto: _ => Result.Exito(
            new ExtraccionEstructuradaDto("Formación", new Dictionary<string, string?>(), 10, null, CosteEstimado: 0.02m)));
        var segundo = new ProveedorIaFalso("otro", CapacidadesProveedorIa.ExtraccionEstructurada,
            estructuradoPorTexto: _ => throw new OperationCanceledException());

        await Router(TipoContenidoDocumento.Digital, proveedor, segundo: segundo)
            .Invoking(LeerAsync).Should().ThrowAsync<OperationCanceledException>();

        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.ProveedorCodigo.Should().Be(AuditoriaExtraccionIa.ProveedorNinguno, "la fila queda cerrada");
        lectura.CosteEstimado.Should().Be(0.02m);
        lectura.CosteEstimadoOcr.Should().BeNull();
    }

    /// <summary>Una respuesta de pago que no sirvió, y después una llamada que se corta.</summary>
    [Fact]
    public async Task Lo_cobrado_por_una_respuesta_que_no_sirve_no_se_pierde_al_interrumpirse_la_lectura()
    {
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades, resultadoEstructurado: Result.Fallo<ExtraccionEstructuradaDto>(
            Error.Crear("DocumentAIProvider.RespuestaInvalida", "Fallo controlado")), costeSiFalla: 0.05m);
        var segundo = new ProveedorIaFalso("otro", CapacidadesProveedorIa.ExtraccionEstructurada,
            estructuradoPorTexto: _ => throw new OperationCanceledException());

        await Router(TipoContenidoDocumento.Digital, proveedor, segundo: segundo)
            .Invoking(LeerAsync).Should().ThrowAsync<OperationCanceledException>();

        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.ProveedorCodigo.Should().Be(AuditoriaExtraccionIa.ProveedorNinguno, "la fila queda cerrada");
        lectura.CosteEstimado.Should().Be(0.05m);
        Cuenta(lectura).Should().BeTrue();
    }

    [Theory]
    [InlineData(TipoContenidoDocumento.Digital)]
    [InlineData(TipoContenidoDocumento.Escaneado)]
    public async Task Una_lectura_cancelada_deja_anotado_lo_que_se_sabe_de_su_gasto(TipoContenidoDocumento tipo)
    {
        using var pedida = new CancellationTokenSource();
        OperationCanceledException Cancelar()
        {
            pedida.Cancel();
            return new OperationCanceledException(pedida.Token);
        }

        var proveedor = tipo == TipoContenidoDocumento.Digital
            ? new ProveedorIaFalso("anthropic", Capacidades, estructuradoPorTexto: _ => throw Cancelar())
            : new ProveedorIaFalso("anthropic", Capacidades,
                textoPorNombreArchivo: n => n.EndsWith("1.png", StringComparison.Ordinal)
                    ? Result.Exito(new TextoExtraccionDto("página leída", CosteEstimado: 0.01m))
                    : throw Cancelar());

        // Ocho páginas: solo un escaneado largo se lee página a página.
        await Router(tipo, proveedor, paginas: 8)
            .Invoking(r => r.ProcesarAsync(Archivo, "documento.pdf", "Formación", _documentoId, pedida.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.ProveedorCodigo.Should().Be(AuditoriaExtraccionIa.ProveedorNinguno, "la fila queda cerrada");
        lectura.ProveedoresInvocados.Should().Be("anthropic");
        lectura.Incidencias.Should().Be(AuditoriaExtraccionIa.IncidenciaInterrumpida);
        lectura.CosteEstimado.Should().BeNull();
        lectura.CosteEstimadoOcr.Should().Be(tipo == TipoContenidoDocumento.Digital ? null : 0.01m);
        Cuenta(lectura).Should().BeTrue();
    }

    [Fact]
    public async Task Al_cancelar_la_ampliacion_queda_el_gasto_ya_conocido()
    {
        using var pedida = new CancellationTokenSource();
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades,
            textoPorNombreArchivo: n =>
            {
                if (n != "pagina-4.png")
                    return Result.Exito(new TextoExtraccionDto("página leída", CosteEstimado: 0.01m));
                pedida.Cancel();
                throw new OperationCanceledException(pedida.Token);
            },
            estructuradoPorTexto: _ => Result.Exito(
                new ExtraccionEstructuradaDto("Formación", new Dictionary<string, string?>(), 10, null, CosteEstimado: 0.02m)));
        // Con tan poca confianza se pide una segunda estructuración, también de pago: se suman.
        var segundo = new ProveedorIaFalso("otro", CapacidadesProveedorIa.ExtraccionEstructurada,
            estructuradoPorTexto: _ => Result.Exito(
                new ExtraccionEstructuradaDto("Formación", new Dictionary<string, string?>(), 10, null, CosteEstimado: 0.03m)));

        await Router(TipoContenidoDocumento.Escaneado, proveedor, paginas: 8, segundo: segundo)
            .Invoking(r => r.ProcesarAsync(Archivo, "documento.pdf", "Formación", _documentoId, pedida.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.CosteEstimado.Should().Be(0.05m);
        lectura.CosteEstimadoOcr.Should().Be(0.04m);
        Cuenta(lectura).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lo_que_responde_el_proveedor_tras_la_cancelacion_deja_anotado_su_coste(bool sirve)
    {
        using var pedida = new CancellationTokenSource();
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades, estructuradoPorTexto: _ =>
        {
            pedida.Cancel();
            return sirve
                ? Result.Exito(new ExtraccionEstructuradaDto("Formación", new Dictionary<string, string?>(), 99, null, CosteEstimado: 0.02m))
                : Result.Fallo<ExtraccionEstructuradaDto>(Error.Crear("DocumentAIProvider.RespuestaInvalida", "Fallo controlado"));
        }, costeSiFalla: 0.02m);
        var leer = Router(TipoContenidoDocumento.Digital, proveedor)
            .Invoking(r => r.ProcesarAsync(Archivo, "documento.pdf", "Formación", _documentoId, pedida.Token));

        // Lo leído no se guarda en la caché de una pantalla que ya se ha cerrado: repetir la lectura la vuelve a pagar.
        if (sirve)
            await leer.Should().ThrowAsync<OperationCanceledException>();
        else
            (await leer.Should().NotThrowAsync()).Which.EsFallido.Should().BeTrue();

        _unidad.TokensDeGuardado.Should().Equal(sirve ? [] : [CancellationToken.None]);
        _cache.Entradas.Should().BeEmpty();
        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.ProveedorCodigo.Should().Be(AuditoriaExtraccionIa.ProveedorNinguno, "la fila queda cerrada");
        lectura.CosteEstimado.Should().Be(0.02m);
        Cuenta(lectura).Should().BeTrue();
    }

    /// <summary>Un cero anotado diría que consta que no se cobró, y la llamada cortada pudo cobrar.</summary>
    [Fact]
    public async Task Un_coste_cero_antes_de_la_interrupcion_no_se_anota_y_la_lectura_cuenta()
    {
        using var pedida = new CancellationTokenSource();
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades, estructuradoPorTexto: _ => Result.Exito(
            new ExtraccionEstructuradaDto("Formación", new Dictionary<string, string?>(), 10, null, CosteEstimado: 0m)));
        var segundo = new ProveedorIaFalso("otro", CapacidadesProveedorIa.ExtraccionEstructurada, estructuradoPorTexto: _ =>
        {
            pedida.Cancel();
            throw new OperationCanceledException(pedida.Token);
        });

        await Router(TipoContenidoDocumento.Digital, proveedor, segundo: segundo)
            .Invoking(r => r.ProcesarAsync(Archivo, "documento.pdf", "Formación", _documentoId, pedida.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.ProveedorCodigo.Should().Be(AuditoriaExtraccionIa.ProveedorNinguno, "la fila queda cerrada");
        lectura.CosteEstimado.Should().BeNull();
        Cuenta(lectura).Should().BeTrue();
    }

    /// <summary>La persona cambia de Tenant con la lectura en marcha: nada de ella puede acabar en el nuevo.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Si_ya_no_se_ve_la_reserva_se_cierra_esa_fila_y_no_se_guarda_nada_mas(bool sirve, bool falloAlCerrar)
    {
        var error = Error.Crear("DocumentAIProvider.RespuestaInvalida", "Fallo controlado");
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades, estructuradoPorTexto: _ =>
        {
            _auditoria.FueraDelTenantActual = true;
            return sirve
                ? Result.Exito(new ExtraccionEstructuradaDto("Formación", new Dictionary<string, string?>(), 99, null, CosteEstimado: 0.02m))
                : Result.Fallo<ExtraccionEstructuradaDto>(error);
        }, costeSiFalla: 0.02m);
        if (falloAlCerrar)
            _reservas.FalloAlCompletar = new InvalidOperationException("sin conexión");

        var resultado = await LeerAsync(Router(TipoContenidoDocumento.Digital, proveedor));

        resultado.EsExitoso.Should().Be(sirve);
        _unidad.TokensDeGuardado.Should().BeEmpty();
        _cache.Entradas.Should().BeEmpty();
        _cache.Vinculos.Should().BeEmpty();
        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.CosteEstimado.Should().Be(falloAlCerrar ? null : 0.02m);
        lectura.ProveedorCodigo.Should().Be(falloAlCerrar ? AuditoriaExtraccionIa.ProveedorReserva
            : sirve ? "anthropic" : AuditoriaExtraccionIa.ProveedorNinguno);
        Cuenta(lectura).Should().BeTrue();
    }

    /// <summary>Al cerrar el navegador, el contexto de quien llama puede estar desechado cuando el proveedor responde.</summary>
    [Fact]
    public async Task Cancelada_la_lectura_cualquier_error_al_guardarla_cierra_la_fila_con_su_coste()
    {
        using var pedida = new CancellationTokenSource();
        _cache.FalloAlGuardar = new ObjectDisposedException("contexto");
        var proveedor = new ProveedorIaFalso("anthropic", Capacidades, estructuradoPorTexto: _ =>
        {
            pedida.Cancel();
            return Result.Exito(new ExtraccionEstructuradaDto("Formación", new Dictionary<string, string?>(), 99, null, CosteEstimado: 0.02m));
        });

        await Router(TipoContenidoDocumento.Digital, proveedor)
            .Invoking(r => r.ProcesarAsync(Archivo, "documento.pdf", "Formación", _documentoId, pedida.Token))
            .Should().ThrowAsync<ObjectDisposedException>();

        var lectura = _auditoria.Auditorias.Should().ContainSingle().Subject;
        lectura.ProveedorCodigo.Should().Be(AuditoriaExtraccionIa.ProveedorNinguno, "la fila queda cerrada");
        lectura.CosteEstimado.Should().Be(0.02m);
    }

    private const CapacidadesProveedorIa Capacidades =
        CapacidadesProveedorIa.OcrImagenAEscaneado | CapacidadesProveedorIa.ExtraccionEstructurada;

    private static bool Cuenta(AuditoriaExtraccionIa auditoria) => AuditoriaExtraccionIa.CuentaComoLectura.Compile()(auditoria);

    private static ProveedorIaFalso Proveedor(
        Result<TextoExtraccionDto>? texto = null, Result<ExtraccionEstructuradaDto>? estructurado = null) =>
        new("anthropic", Capacidades, texto, estructurado);

    private Task<Result<ExtraccionEstructuradaDto>> LeerAsync(DocumentAIRouterService router) =>
        router.ProcesarAsync(Archivo, "documento.pdf", "Formación", _documentoId);

    private DocumentAIRouterService Router(
        TipoContenidoDocumento tipo, IDocumentAIProvider proveedor, int paginas = 2,
        Result<IReadOnlyList<string>>? texto = null, ExtractorTextoDigitalServiceFalso? extractor = null,
        Result<ClasificacionDocumentoDto>? clasificacion = null, IDocumentAIProvider? segundo = null)
    {
        bool[] conTexto = [.. Enumerable.Range(0, paginas).Select(i =>
            tipo == TipoContenidoDocumento.Digital || (tipo == TipoContenidoDocumento.Mixto && i == 0))];
        return new DocumentAIRouterService(
            _clasificador = new ClasificadorDocumentoServiceFalso(clasificacion ?? Result.Exito(new ClasificacionDocumentoDto(tipo, paginas, conTexto))),
            extractor ?? new ExtractorTextoDigitalServiceFalso(texto ?? Result.Exito<IReadOnlyList<string>>([.. conTexto.Select(c => c ? "texto digital" : "")])),
            new LocalizadorPaginasRelevantesService(), new RasterizadorPaginasFalso(), new DocumentAIProviderFactory(segundo is null ? [proveedor] : [proveedor, segundo]),
            _cache, _auditoria, _reservas, _unidad,
            NullLogger<DocumentAIRouterService>.Instance);
    }
}
