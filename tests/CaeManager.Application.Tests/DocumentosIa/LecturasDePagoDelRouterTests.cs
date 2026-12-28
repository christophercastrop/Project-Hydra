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

    private const CapacidadesProveedorIa Capacidades =
        CapacidadesProveedorIa.OcrImagenAEscaneado | CapacidadesProveedorIa.ExtraccionEstructurada;

    private static bool Cuenta(AuditoriaExtraccionIa auditoria) => AuditoriaExtraccionIa.CuentaComoLectura.Compile()(auditoria);

    private static ProveedorIaFalso Proveedor(
        Result<TextoExtraccionDto>? texto = null, Result<ExtraccionEstructuradaDto>? estructurado = null) =>
        new("anthropic", Capacidades, texto, estructurado);

    private Task<Result<ExtraccionEstructuradaDto>> LeerAsync(DocumentAIRouterService router) =>
        router.ProcesarAsync(Archivo, "documento.pdf", "Formación", _documentoId);

    private DocumentAIRouterService Router(TipoContenidoDocumento tipo, IDocumentAIProvider proveedor, int paginas = 2, Result<IReadOnlyList<string>>? texto = null,
        ExtractorTextoDigitalServiceFalso? extractor = null)
    {
        bool[] conTexto = [.. Enumerable.Range(0, paginas).Select(i =>
            tipo == TipoContenidoDocumento.Digital || (tipo == TipoContenidoDocumento.Mixto && i == 0))];
        return new DocumentAIRouterService(
            _clasificador = new ClasificadorDocumentoServiceFalso(Result.Exito(new ClasificacionDocumentoDto(tipo, paginas, conTexto))),
            extractor ?? new ExtractorTextoDigitalServiceFalso(texto ?? Result.Exito<IReadOnlyList<string>>([.. conTexto.Select(c => c ? "texto digital" : "")])),
            new LocalizadorPaginasRelevantesService(), new RasterizadorPaginasFalso(), new DocumentAIProviderFactory([proveedor]),
            new ExtraccionIaCacheRepositorioFalso(), _auditoria, _reservas, new UnitOfWorkFalso(),
            NullLogger<DocumentAIRouterService>.Instance);
    }
}
