using System.Globalization;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Commands.RenovarDocumento;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Vehiculos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Vehiculos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// OWASP ASVS 4.0.3 V12.1/V12.2: «hasta que haya antivirus, todo fichero que entre como Documento se valida por firma».
/// Crear y Renovar reciben una clave de archivo ya almacenado y no pueden fiarse de quien la mandó: comprueban la firma
/// del contenido referenciado con el mismo validador que la subida directa. Cada rechazo lleva su control positivo (el
/// mismo escenario con un PDF real pasa) para que el rojo no se deba a otra cosa. Contextos falsos, sin Postgres.
/// </summary>
public class CrearRenovarDocumentoValidanArchivoAlmacenadoTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    internal static readonly byte[] PdfValido = "%PDF-1.4\n%%EOF"u8.ToArray();
    private static readonly byte[] Ejecutable = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00];

    [Fact]
    public async Task Si_hay_un_especifico_el_alta_solo_crea_un_general_tras_confirmarlo()
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "original.pdf");
        var destino = new DestinatarioDocumento(Guid.NewGuid(), Guid.NewGuid());
        var especifico = Documento.DeTrabajador(trabajador.Id, tipo.Id, Hoy, VigenciaDocumento.NoCaduca, destinatario: destino);
        documentos.Documentos.Add(especifico);
        var pedido = NuevoCrear(trabajador.Id, tipo.Id, clave);

        (await handler.Handle(pedido, default)).Error.Codigo.Should().Be("Documento.DestinoAmbiguo");
        documentos.Documentos.Should().ContainSingle().Which.Should().BeSameAs(especifico);
        var alta = await handler.Handle(pedido with { GeneralConfirmado = true }, default);
        alta.EsExitoso.Should().BeTrue();
        documentos.Documentos.Single(d => d.Id == alta.Valor).Destinatario.Should().BeNull();
        especifico.Destinatario.Should().Be(destino);
        DocumentoOperativo.Es(especifico).Should().BeTrue();
    }

    [Fact]
    public async Task Crear_con_un_archivo_cuyo_contenido_es_un_PDF_real_se_acepta()
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("control: un PDF con firma %PDF- pasa");
        documentos.Documentos.Should().ContainSingle().Which.ArchivoUrl.Should().Be(clave);
    }

    [Theory]
    [InlineData("documento.pdf")] // ejecutable disfrazado de PDF
    [InlineData("documento.png")] // ejecutable disfrazado de imagen
    [InlineData("documento.docx")] // ejecutable disfrazado de Word
    public async Task Crear_con_una_firma_falsa_se_rechaza_con_el_error_localizado_y_no_deja_Documento(string nombre)
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(Ejecutable), nombre);

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        resultado.Error.Mensaje.Should().Be(ValidadorFirmaArchivo.MensajeDocumentoNoValido);
        documentos.Documentos.Should().BeEmpty("un archivo cuyo contenido no es lo que dice su extensión no entra como Documento");
    }

    [Theory]
    [InlineData("programa.exe")]
    [InlineData("paquete.zip")]
    [InlineData("pagina.html")]
    public async Task Crear_con_una_extension_que_no_es_de_documento_se_rechaza_aunque_la_firma_sea_valida(string nombre)
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), nombre);

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        documentos.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Crear_con_una_clave_que_no_existe_en_el_almacenamiento_se_rechaza_sin_lanzar()
    {
        var (handler, documentos, _, trabajador, tipo) = PrepararCrear();

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, "falso-99-inexistente.pdf"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        documentos.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Renovar_con_un_archivo_nuevo_cuyo_contenido_es_un_PDF_real_se_acepta_y_sustituye_al_vigente()
    {
        var (handler, documentos, almacen, documento) = PrepararRenovar();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave) with
        {
            FechaEmision = documento.FechaEmision
        }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("control: un PDF con firma %PDF- pasa");
        documentos.Documentos.Should().HaveCount(2, "el vigente pasa al historial y nace el nuevo");
        documentos.Documentos.Single(d => d.Id == resultado.Valor).FechaVencimiento.Should().Be(
            documento.FechaEmision.AddMonths(12), "un archivo nuevo sí usa el plazo actual aunque no cambie la emisión");
    }

    [Fact]
    public async Task Si_aparece_un_especifico_durante_la_copia_no_se_sustituye_el_general_sin_confirmacion()
    {
        var (handler, documentos, almacen, general) = PrepararRenovar();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "devuelto.pdf");
        var pedido = NuevoRenovar(general.Id, clave) with { AdjuntoSinDestinoConfirmado = true };
        documentos.Documentos.Add(Documento.DeEmpresa(general.EmpresaId!.Value, general.TipoDocumentoId, Hoy,
            VigenciaDocumento.NoCaduca, destinatario: new DestinatarioDocumento(Guid.NewGuid())));

        (await handler.Handle(pedido, default)).Error.Codigo.Should().Be("Documento.DestinoAmbiguo");
        documentos.Documentos.Should().HaveCount(2);
        DocumentoOperativo.Es(general).Should().BeTrue();
    }

    [Fact]
    public async Task Renovar_con_una_firma_falsa_se_rechaza_con_el_error_localizado_y_no_toca_el_Documento()
    {
        var (handler, documentos, almacen, documento) = PrepararRenovar();
        var versionAntes = documento.Version;
        var clave = await almacen.GuardarAsync(new MemoryStream(Ejecutable), "documento.pdf");

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        resultado.Error.Mensaje.Should().Be(ValidadorFirmaArchivo.MensajeDocumentoNoValido);
        documentos.Documentos.Should().ContainSingle("no nace ningún Documento nuevo");
        documento.Version.Should().Be(versionAntes, "el vigente no se toca");
    }

    [Fact]
    public async Task Renovar_con_una_clave_inexistente_se_rechaza_sin_lanzar()
    {
        var (handler, documentos, _, documento) = PrepararRenovar();

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, "falso-99-inexistente.pdf"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        documentos.Documentos.Should().ContainSingle();
    }

    [Fact]
    public async Task Renovar_sin_archivo_nuevo_corrige_fechas_sin_leer_el_almacenamiento()
    {
        var (handler, _, _, documento) = PrepararRenovar();

        var emision = documento.FechaEmision.AddDays(-1);
        var resultado = await handler.Handle(NuevoRenovar(documento.Id, null) with { FechaEmision = emision }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("sin archivo nuevo no hay contenido que validar");
        resultado.Valor.Should().Be(documento.Id, "corregir fechas no cambia el Id");
        documento.FechaVencimiento.Should().Be(emision.AddMonths(12));
    }

    [Theory]
    [InlineData(6, 6)] // la escrita llega antes que los 12 meses del tipo
    [InlineData(18, 12)] // la escrita llega después: la calculada es el máximo
    public async Task Crear_con_vencimiento_automatico_vence_en_la_fecha_que_llegue_antes(int mesesEscritos, int mesesEsperados)
    {
        var (handler, documentos, _, trabajador, tipo) = PrepararCrear();

        var resultado = await handler.Handle(
            NuevoCrear(trabajador.Id, tipo.Id, null) with { FechaVencimientoManual = Hoy.AddMonths(mesesEscritos) }, default);

        resultado.EsExitoso.Should().BeTrue();
        documentos.Documentos.Should().ContainSingle().Which.FechaVencimiento.Should().Be(Hoy.AddMonths(mesesEsperados));
    }

    [Theory]
    [InlineData(6, 6)]
    [InlineData(18, 12)]
    public async Task Renovar_con_archivo_nuevo_vence_en_la_fecha_que_llegue_antes(int mesesEscritos, int mesesEsperados)
    {
        var (handler, documentos, almacen, documento) = PrepararRenovar();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave) with
        {
            FechaVencimientoManual = Hoy.AddMonths(mesesEscritos),
            NoCaduca = false
        }, default);

        documentos.Documentos.Single(d => d.Id == resultado.Valor).FechaVencimiento.Should().Be(Hoy.AddMonths(mesesEsperados));
    }

    [Fact]
    public async Task Corregir_la_emision_sin_archivo_nuevo_no_alarga_el_vencimiento_propio_del_documento()
    {
        var (handler, _, _, documento) = PrepararRenovar();
        documento.CorregirVigencia(Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(60)));

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, null), default);

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaEmision.Should().Be(Hoy);
        documento.FechaVencimiento.Should().Be(Hoy.AddDays(60));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Nota interna")]
    public async Task Vaciar_a_la_vista_el_vencimiento_propio_vuelve_al_calculado(string? comentarios)
    {
        var (handler, _, _, documento) = PrepararRenovar();
        documento.CorregirVigencia(Hoy, VigenciaDocumento.VenceEl(Hoy.AddDays(60)));

        var resultado = await handler.Handle(new RenovarDocumentoCommand(
            documento.Id, Hoy, null, null, comentarios, documento.Version, VencimientoRevisado: true), default);

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaVencimiento.Should().Be(Hoy.AddMonths(12));
        documento.Comentarios.Should().Be(comentarios);
    }

    [Theory]
    [InlineData(6, 6)]
    [InlineData(18, 12)]
    public async Task Corregir_a_mano_el_vencimiento_propio_lo_sustituye_con_la_calculada_como_maximo(int mesesEscritos, int mesesEsperados)
    {
        var (handler, _, _, documento) = PrepararRenovar();
        documento.CorregirVigencia(Hoy, VigenciaDocumento.VenceEl(Hoy.AddDays(60)));

        var resultado = await handler.Handle(new RenovarDocumentoCommand(
            documento.Id, Hoy, Hoy.AddMonths(mesesEscritos), null, null, documento.Version, VencimientoRevisado: true), default);

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaVencimiento.Should().Be(Hoy.AddMonths(mesesEsperados));
    }

    [Fact]
    public async Task Renovar_con_archivo_nuevo_no_hereda_el_vencimiento_propio_del_anterior()
    {
        var (handler, documentos, almacen, documento) = PrepararRenovar();
        documento.CorregirVigencia(Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(60)));
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave), default);

        documentos.Documentos.Single(d => d.Id == resultado.Valor).FechaVencimiento.Should().Be(Hoy.AddMonths(12));
    }

    [Fact]
    public async Task Corregir_la_emision_a_un_dia_posterior_al_vencimiento_propio_se_rechaza_sin_tocar_el_documento()
    {
        var (handler, _, _, documento) = PrepararRenovar();
        documento.CorregirVigencia(Hoy.AddDays(-30), VigenciaDocumento.VenceEl(Hoy.AddDays(-1)));

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, null), default);

        resultado.Error.Codigo.Should().Be("Documento.VencimientoAnteriorALaEmision");
        documento.FechaEmision.Should().Be(Hoy.AddDays(-30));
        documento.FechaVencimiento.Should().Be(Hoy.AddDays(-1));
    }

    [Theory]
    [InlineData("es-ES", "La fecha de vencimiento (")]
    [InlineData("ca-ES", "La data de venciment (")]
    public async Task Crear_con_un_vencimiento_anterior_a_la_emision_se_rechaza_con_su_texto(string cultura, string comienzo)
    {
        var (handler, documentos, _, trabajador, tipo) = PrepararCrear();
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var resultado = await handler.Handle(
                NuevoCrear(trabajador.Id, tipo.Id, null) with { FechaVencimientoManual = Hoy.AddDays(-1) }, default);

            resultado.Error.Codigo.Should().Be("Documento.VencimientoAnteriorALaEmision");
            resultado.Error.Mensaje.Should().StartWith(comienzo)
                .And.Contain(Hoy.AddDays(-1).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture))
                .And.Contain(Hoy.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture));
            documentos.Documentos.Should().BeEmpty();
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    private static readonly Error YaVencio = Error.Crear("Prueba.YaVencio", "El documento ya habría vencido.");

    // El tipo de estas pruebas tiene un plazo de 12 meses: -13 lo pasa la emisión sola y -2 una fecha escrita de ayer.
    [Theory]
    [InlineData(-13, null, true, false)]
    [InlineData(-2, -1, true, false)]
    [InlineData(-2, 0, true, true)]
    [InlineData(-12, null, true, true)]
    [InlineData(-13, null, false, true)]
    [InlineData(-2, -1, false, true)]
    public async Task Crear_solo_rechaza_un_documento_ya_vencido_si_se_le_pide(
        int mesesEmision, int? diasVencimiento, bool seLePide, bool nace)
    {
        var (handler, documentos, _, trabajador, tipo) = PrepararCrear();

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, null) with
        {
            FechaEmision = Hoy.AddMonths(mesesEmision),
            FechaVencimientoManual = diasVencimiento is { } dias ? Hoy.AddDays(dias) : null,
            ErrorSiYaVencio = seLePide ? YaVencio : null
        }, default);

        resultado.EsExitoso.Should().Be(nace);
        documentos.Documentos.Should().HaveCount(nace ? 1 : 0);
        if (!nace)
            resultado.Error.Should().Be(YaVencio);
    }

    [Theory]
    [InlineData(-13, null, true, false)]
    [InlineData(-2, -1, true, false)]
    [InlineData(-2, 0, true, true)]
    [InlineData(-13, null, false, true)]
    [InlineData(-2, -1, false, true)]
    public async Task Renovar_solo_rechaza_un_documento_ya_vencido_si_se_le_pide_y_entonces_no_sustituye_al_vigente(
        int mesesEmision, int? diasVencimiento, bool seLePide, bool sustituye)
    {
        var (handler, documentos, almacen, documento) = PrepararRenovar();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave) with
        {
            FechaEmision = Hoy.AddMonths(mesesEmision),
            FechaVencimientoManual = diasVencimiento is { } dias ? Hoy.AddDays(dias) : null,
            NoCaduca = false,
            ErrorSiYaVencio = seLePide ? YaVencio : null
        }, default);

        resultado.EsExitoso.Should().Be(sustituye);
        documentos.Documentos.Should().HaveCount(sustituye ? 2 : 1);
        documento.SustituidoEnUtc.HasValue.Should().Be(sustituye);
        if (!sustituye)
            resultado.Error.Should().Be(YaVencio);
    }

    [Fact]
    public async Task Crear_con_vencimiento_el_mismo_dia_de_la_emision_se_acepta()
    {
        var (handler, documentos, _, trabajador, tipo) = PrepararCrear();

        var resultado = await handler.Handle(
            NuevoCrear(trabajador.Id, tipo.Id, null) with { FechaVencimientoManual = Hoy }, default);

        resultado.EsExitoso.Should().BeTrue();
        documentos.Documentos.Should().ContainSingle().Which.FechaVencimiento.Should().Be(Hoy);
    }

    [Fact]
    public async Task Guardar_sin_cambiar_comentarios_recalcula_la_vigencia_automatica_sin_confirmar()
    {
        var (handler, _, _, documento) = PrepararRenovar();
        documento.CorregirVigencia(documento.FechaEmision, VigenciaDocumento.SinConfirmar);

        var resultado = await handler.Handle(new RenovarDocumentoCommand(
            documento.Id, documento.FechaEmision, null, null, documento.Comentarios, documento.Version), default);

        resultado.EsExitoso.Should().BeTrue();
        documento.FechaVencimiento.Should().Be(documento.FechaEmision.AddMonths(12));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Guardar_solo_comentarios_conserva_el_vencimiento_aunque_haya_cambiado_el_tipo(bool reenviaVencimiento)
    {
        var (handler, _, _, documento) = PrepararRenovar();
        documento.AdjuntarArchivo("original.pdf");
        var vencimiento = documento.FechaVencimiento;
        vencimiento.Should().NotBe(documento.FechaEmision.AddMonths(12), "el tipo actual calcula otra fecha");

        // La ficha reenvía la fecha propia del documento y el formulario de edición no envía ninguna.
        var resultado = await handler.Handle(new RenovarDocumentoCommand(
            documento.Id, documento.FechaEmision, reenviaVencimiento ? vencimiento : null,
            reenviaVencimiento ? null : documento.ArchivoUrl, "Nota interna", documento.Version), default);

        resultado.Valor.Should().Be(documento.Id);
        documento.Comentarios.Should().Be("Nota interna");
        documento.FechaVencimiento.Should().Be(vencimiento);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Crear_con_clave_nula_o_vacia_crea_el_Documento_sin_archivo(string? clave)
    {
        var (handler, documentos, _, trabajador, tipo) = PrepararCrear();

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        var documento = documentos.Documentos.Should().ContainSingle().Which;
        documento.Id.Should().Be(resultado.Valor);
        documento.ArchivoUrl.Should().BeNull();
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    [InlineData("\u00A0")]
    [InlineData("\u2007")]
    [InlineData("\u202F")]
    [InlineData("\u3000")]
    [InlineData("\uFEFF")]
    [InlineData(" \u00A0\uFEFF\u2007\t\u202F\u3000")]
    public async Task Crear_rechaza_una_clave_de_solo_espacios_sin_crear_documento(string clave)
    {
        // El rechazo debe venir del comando incluso si el verificador de contenido acepta cualquier clave.
        var (handler, documentos, _, trabajador, tipo) = PrepararCrear(verificador: new VerificadorArchivoAlmacenadoPermisivo());

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        resultado.Error.Mensaje.Should().Be(ValidadorFirmaArchivo.MensajeDocumentoNoValido);
        documentos.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Crear_acepta_la_clave_valida_y_rechaza_la_de_solo_espacios_sin_alterar_el_primer_documento()
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");

        var conArchivo = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave), CancellationToken.None);
        var soloEspacios = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, "\u00A0 \u00A0"), CancellationToken.None);

        conArchivo.EsExitoso.Should().BeTrue();
        soloEspacios.Error.Codigo.Should().Be("Documento.ArchivoNoValido");
        var documento = documentos.Documentos.Should().ContainSingle().Which;
        documento.Id.Should().Be(conArchivo.Valor);
        documento.ArchivoUrl.Should().Be(clave);
    }

    [Fact]
    public async Task Renovar_con_una_clave_de_solo_espacios_no_cuenta_como_archivo_nuevo_y_conserva_el_archivo_vigente()
    {
        var (handler, documentos, _, documento) = PrepararRenovar();
        var archivoAntes = documento.ArchivoUrl;

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, " 　"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue("sin archivo nuevo se corrigen las fechas del vigente");
        documentos.Documentos.Should().ContainSingle("no nace ninguna versión nueva");
        documento.ArchivoUrl.Should().Be(archivoAntes, "una clave de solo espacios no pisa el archivo vigente");
    }

    [Fact]
    public async Task Crear_no_lee_el_archivo_de_quien_no_ve_al_propietario()
    {
        var mundo = new MundoAcreditaciones();
        var trabajador = mundo.Trabajador();
        var tipo = mundo.Tipo(RequisitoDocumental.No);
        var almacen = new AlmacenQueCuentaAperturas();
        var handler = new CrearDocumentoCommandHandler(
            new DocumentoRepositorioFalso(), mundo.TiposDocumentoContexto, mundo.TrabajadoresContexto, new VehiculosVacios(),
            new ProyectosQueryContextFalso(), new EmpresasQueryContextFalso(), new UnitOfWorkFalso(),
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), mundo.Servicio(),
            new PublisherFalso(), new AlcanceDatosServiceFalso(trabajadorIdsVisibles: []), new VerificadorArchivoAlmacenado(almacen), new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(),
            mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(), new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, "tenant/ajeno.pdf"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.PropietarioNoEncontrado", "fuera de la cartera se responde como si no existiera");
        almacen.Aperturas.Should().Be(0, "no se lee ningún archivo antes de comprobar el alcance de cartera");
    }

    [Fact]
    public async Task Renovar_no_lee_el_archivo_de_quien_no_ve_al_Documento()
    {
        var mundo = new MundoAcreditaciones();
        var tipo = mundo.Tipo(RequisitoDocumental.No, AmbitoAplicacion.Empresa, "Certificado");
        var documento = mundo.DocumentoDeEmpresa(tipo);
        var documentos = new DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var almacen = new AlmacenQueCuentaAperturas();
        var handler = new RenovarDocumentoCommandHandler(
            documentos, mundo.TiposDocumentoContexto, new AlcanceDatosServiceFalso(empresaIdsParaGestion: []),
            new ProyectosQueryContextFalso(), new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(),
            mundo.Acreditaciones, mundo.Servicio(), new SerializacionAltasAcreditacionEmpresaFalsa(), new PublisherFalso(), new UnitOfWorkFalso(),
            new VerificadorArchivoAlmacenado(almacen), mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(), new RelevoDeteccionTrabajadoresFalso());

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, "tenant/ajeno.pdf"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
        almacen.Aperturas.Should().Be(0, "no se lee ningún archivo antes de comprobar el alcance de cartera");
    }

    [Fact]
    public async Task Crear_con_un_Id_reservado_hace_nacer_el_Documento_con_ese_Id()
    {
        var (handler, documentos, almacen, trabajador, tipo) = PrepararCrear();
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");
        var reservado = IdentificadorEntidad.Nuevo();

        var resultado = await handler.Handle(NuevoCrear(trabajador.Id, tipo.Id, clave) with { DocumentoIdReservado = reservado }, CancellationToken.None);

        resultado.Valor.Should().Be(reservado);
        documentos.Documentos.Should().ContainSingle().Which.Id.Should().Be(reservado);
    }

    [Fact]
    public async Task Renovar_con_un_Id_reservado_lo_da_al_que_nace_y_no_toca_el_del_anterior()
    {
        var (handler, documentos, almacen, documento) = PrepararRenovar();
        var idAnterior = documento.Id;
        var clave = await almacen.GuardarAsync(new MemoryStream(PdfValido), "documento.pdf");
        var reservado = IdentificadorEntidad.Nuevo();

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave) with { DocumentoIdReservado = reservado }, CancellationToken.None);

        resultado.Valor.Should().Be(reservado);
        documento.Id.Should().Be(idAnterior);
        documentos.Documentos.Select(d => d.Id).Should().BeEquivalentTo([idAnterior, reservado]);
    }

    [Fact]
    public async Task Renovar_sin_archivo_nuevo_no_aplica_el_Id_reservado_al_Documento_existente()
    {
        var (handler, _, _, documento) = PrepararRenovar();
        var idOriginal = documento.Id;

        var resultado = await handler.Handle(NuevoRenovar(documento.Id, null) with { DocumentoIdReservado = IdentificadorEntidad.Nuevo() }, CancellationToken.None);

        resultado.Valor.Should().Be(idOriginal);
        documento.Id.Should().Be(idOriginal);
    }

    internal static CrearDocumentoCommand NuevoCrear(Guid trabajadorId, Guid tipoId, string? clave) =>
        new(trabajadorId, null, null, null, null, tipoId, Hoy, null, clave, null);

    [Theory]
    [InlineData("es-ES", null, "Este documento no se puede modificar porque se está usando en un requerimiento. Para cambiar las fechas, la vigencia o el archivo, sube una versión nueva.")]
    [InlineData("ca-ES", "original.pdf", "Aquest document no es pot modificar perquè s'està fent servir en un requeriment. Per canviar les dates, la vigència o el fitxer, puja'n una versió nova.")]
    public async Task Corregir_sin_archivo_nuevo_solo_revela_el_uso_en_un_requerimiento(
        string cultura, string? clave, string mensaje)
    {
        var unidad = new UnitOfWorkFalso { ExcepcionAlGuardar = new DocumentoValidadoException(new InvalidOperationException()) };
        var (handler, documentos, _, documento) = PrepararRenovar(unidad: unidad);
        documento.AdjuntarArchivo("original.pdf");
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var resultado = await handler.Handle(NuevoRenovar(documento.Id, clave) with
            {
                FechaEmision = documento.FechaEmision.AddDays(-1)
            }, default);
            resultado.Error.Codigo.Should().Be("Documento.EnUso");
            resultado.Error.Mensaje.Should().Be(mensaje);
            documentos.Documentos.Should().ContainSingle();
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    internal static RenovarDocumentoCommand NuevoRenovar(Guid documentoId, string? clave) =>
        new(documentoId, Hoy, null, clave, null, NoCaduca: true);

    internal static (CrearDocumentoCommandHandler Handler, DocumentoRepositorioFalso Documentos, FileStorageServiceFalso Almacen,
        Domain.Trabajadores.Trabajador Trabajador, TipoDocumento Tipo) PrepararCrear(
            ActorAuditoria? actor = null, IVerificadorArchivoAlmacenado? verificador = null)
    {
        var mundo = new MundoAcreditaciones();
        var trabajador = mundo.Trabajador();
        var tipo = mundo.Tipo(RequisitoDocumental.No);
        var documentos = new DocumentoRepositorioFalso();
        var almacen = new FileStorageServiceFalso();
        var handler = new CrearDocumentoCommandHandler(
            documentos, mundo.TiposDocumentoContexto, mundo.TrabajadoresContexto, new VehiculosVacios(),
            new ProyectosQueryContextFalso(), new EmpresasQueryContextFalso(), new UnitOfWorkFalso(),
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), mundo.Servicio(),
            new PublisherFalso(), new AlcanceDatosServiceFalso(), verificador ?? new VerificadorArchivoAlmacenado(almacen), new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(),
            mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(actor), new TransaccionDeComandoFalsa());
        return (handler, documentos, almacen, trabajador, tipo);
    }

    internal static (RenovarDocumentoCommandHandler Handler, DocumentoRepositorioFalso Documentos, FileStorageServiceFalso Almacen,
        Documento Documento) PrepararRenovar(ActorAuditoria? actor = null, UnitOfWorkFalso? unidad = null)
    {
        var mundo = new MundoAcreditaciones();
        var tipo = mundo.Tipo(RequisitoDocumental.No, AmbitoAplicacion.Empresa, "Certificado");
        var documento = mundo.DocumentoDeEmpresa(tipo);
        var documentos = new DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var almacen = new FileStorageServiceFalso();
        var handler = new RenovarDocumentoCommandHandler(
            documentos, mundo.TiposDocumentoContexto, new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(),
            new CaminosDeAltaAcreditacionesTests.ColaAnalisisSinUso(), new CurrentUserServiceFalso(), mundo.Acreditaciones,
            mundo.Servicio(), new SerializacionAltasAcreditacionEmpresaFalsa(), new PublisherFalso(), unidad ?? new UnitOfWorkFalso(),
            new VerificadorArchivoAlmacenado(almacen), mundo.GestionAutomatica(), new ActorAuditoriaFijoFalso(actor), new RelevoDeteccionTrabajadoresFalso());
        return (handler, documentos, almacen, documento);
    }

    private sealed class AlmacenQueCuentaAperturas : IFileStorageService
    {
        public int Aperturas { get; private set; }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Aperturas++;
            return Task.FromResult<Stream>(new MemoryStream("%PDF-1.4"u8.ToArray()));
        }

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class VehiculosVacios : IVehiculosQueryContext
    {
        public IQueryable<Vehiculo> Vehiculos => new Integraciones.TestAsyncQueryable<Vehiculo>(Array.Empty<Vehiculo>().AsQueryable());
    }
}
