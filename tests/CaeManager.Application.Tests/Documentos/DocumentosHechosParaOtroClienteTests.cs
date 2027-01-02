using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.Tests.Centros;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>Generarse con un Centro no hace que el Documento sea de su Cliente empresarial: depende de lo que la plantilla pueda escribir.</summary>
public class DocumentosHechosParaOtroClienteTests
{
    private readonly PlantillasQueryContextFalso _plantillas = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly Centro _centroDeOtro = new(Guid.NewGuid(), Guid.NewGuid(), "Planta de otro");
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly Trabajador _trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Nora", "Vidal", "22334455Y");
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly Guid _documentoId = Guid.NewGuid();

    public DocumentosHechosParaOtroClienteTests() => _trabajadores.ListaTrabajadores.Add(_trabajador);

    private Task<bool> SeApartaAsync(Guid versionId, bool conDestino = true) =>
        SeApartaAsync(versionId, _trabajador.Id, _trabajador.EmpresaId, conDestino);

    private async Task<bool> SeApartaAsync(Guid versionId, Guid? trabajadorId, Guid? empresaId, bool conDestino = true)
    {
        _centros.ListaCentros.Add(_centroDeOtro);
        _plantillas.ListaDocumentosGenerados.Add(new DocumentoGenerado(
            versionId, _documentoId, "{}", Guid.NewGuid(), DateTime.UtcNow, trabajadorId, empresaId, _centroDeOtro.Id));
        return (await DocumentosHechosParaOtroCliente.FiltrarAsync(
            _plantillas, _centros, _trabajadores, _documentos, _centroDeOtro.TenantId,
            [_documentoId], conDestino ? Guid.NewGuid() : null, CancellationToken.None)).Ajenos.Contains(_documentoId);
    }

    public static TheoryData<FuenteDatoPlantilla> TodasLasFuentes => new(Enum.GetValues<FuenteDatoPlantilla>());

    /// <summary>Todas, para que una fuente nueva obligue a decidir aquí si habla de un Cliente empresarial.</summary>
    [Theory]
    [MemberData(nameof(TodasLasFuentes))]
    public async Task Se_aparta_solo_si_algun_campo_puede_llevar_datos_del_Cliente_empresarial(FuenteDatoPlantilla fuente)
    {
        var puedeLlevarlos = fuente is FuenteDatoPlantilla.CentroNombre or FuenteDatoPlantilla.CentroDireccion
            or FuenteDatoPlantilla.ClienteRazonSocial or FuenteDatoPlantilla.ClienteCif or FuenteDatoPlantilla.Manual or FuenteDatoPlantilla.Constante;

        (await SeApartaAsync(_plantillas.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni, fuente]))).Should().Be(puedeLlevarlos);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_destino_vale_el_que_no_lleva_datos_de_nadie_y_se_aparta_el_que_si(bool llevaDatos) =>
        (await SeApartaAsync(
            _plantillas.AgregarExterna([llevaDatos ? FuenteDatoPlantilla.ClienteCif : FuenteDatoPlantilla.EmpresaRazonSocial]), conDestino: false))
            .Should().Be(llevaDatos);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_de_una_plantilla_atada_a_un_Centro_o_a_un_Cliente_empresarial_se_aparta(bool alCentro) =>
        (await SeApartaAsync(_plantillas.AgregarExterna(
            [FuenteDatoPlantilla.TrabajadorDni], centroId: alCentro ? _centroDeOtro.Id : null, clienteId: alCentro ? null : _centroDeOtro.ClienteId)))
            .Should().BeTrue("el propio impreso es suyo aunque no se rellene ningún dato suyo");

    /// <summary>En una plantilla de Trabajador la Empresa sale del Centro elegido: si no es la suya, el PDF habla de aquel Centro.</summary>
    [Fact]
    public async Task Los_datos_de_la_Empresa_solo_valen_para_todos_si_es_la_del_Trabajador()
    {
        var version = _plantillas.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni, FuenteDatoPlantilla.EmpresaRazonSocial]);

        (await SeApartaAsync(version, _trabajador.Id, _trabajador.EmpresaId)).Should().BeFalse("control");
        foreach (var (trabajador, empresa) in new (Guid?, Guid?)[] { (_trabajador.Id, _centroDeOtro.EmpresaId), (_trabajador.Id, null), (Guid.NewGuid(), _trabajador.EmpresaId) })
        {
            _plantillas.ListaDocumentosGenerados.Clear();
            (await SeApartaAsync(version, trabajador, empresa)).Should().BeTrue();
        }

        _plantillas.ListaDocumentosGenerados.Clear();
        (await SeApartaAsync(version, trabajadorId: null, _centroDeOtro.EmpresaId)).Should().BeFalse("el de la propia Empresa lleva sus propios datos");
    }

    [Fact]
    public async Task El_lote_distingue_las_fuentes_de_cada_version_sin_abrir_mas_consultas_por_version()
    {
        var destino = Guid.NewGuid();
        _centros.ListaCentros.Add(_centroDeOtro);
        GenerarCon(_plantillas.AgregarExterna([]), _documentoId, _centroDeOtro.Id);
        (await FiltrarAsync([_documentoId], destino)).Should().BeEmpty();
        var lecturas = _plantillas.Lecturas;

        var general = Guid.NewGuid();
        var especifico = Guid.NewGuid();
        var desconocido = Guid.NewGuid();
        GenerarCon(_plantillas.AgregarExterna([FuenteDatoPlantilla.EmpresaRazonSocial, FuenteDatoPlantilla.TrabajadorDni]),
            general, _centroDeOtro.Id);
        GenerarCon(_plantillas.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni, FuenteDatoPlantilla.CentroNombre]),
            especifico, _centroDeOtro.Id);
        GenerarCon(_plantillas.AgregarExterna([], origen: OrigenPlantilla.TalvegPropio), desconocido, _centroDeOtro.Id);

        var ajenos = await FiltrarAsync([_documentoId, general, especifico, desconocido], destino);
        ajenos.Should().BeEquivalentTo(new[] { especifico, desconocido });
        (_plantillas.Lecturas - lecturas).Should().Be(lecturas);
    }

    [Fact]
    public async Task Sin_datos_de_la_Empresa_da_igual_con_cual_se_genero() =>
        (await SeApartaAsync(_plantillas.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni]), _trabajador.Id, _centroDeOtro.EmpresaId)).Should().BeFalse();

    [Fact]
    public async Task El_de_una_plantilla_de_TALVEG_se_aparta_porque_sus_campos_no_constan() =>
        (await SeApartaAsync(_plantillas.AgregarExterna([], origen: OrigenPlantilla.TalvegPropio))).Should().BeTrue();

    [Fact]
    public async Task Si_no_se_puede_leer_la_version_o_la_plantilla_se_aparta()
    {
        (await SeApartaAsync(Guid.NewGuid())).Should().BeTrue();

        var version = _plantillas.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni]);
        _plantillas.ListaPlantillasDocumento.Clear();
        _plantillas.ListaDocumentosGenerados.Clear();
        (await SeApartaAsync(version)).Should().BeTrue();
    }

    /// <summary>Renovar es, casi siempre, subir el mismo papel firmado: la última versión sigue siendo de quien era la primera.</summary>
    [Theory]
    [InlineData(MotivoSustitucionDocumento.Renovacion, true)]
    [InlineData(MotivoSustitucionDocumento.SubidaNueva, true)]
    [InlineData(MotivoSustitucionDocumento.ClasificacionDeDatosExistentes, false)]
    public async Task Una_renovacion_encadenada_sigue_siendo_de_quien_era_el_generado(MotivoSustitucionDocumento motivo, bool seSigue)
    {
        var cadena = CadenaDeTres(motivo);
        GenerarCon(_plantillas.AgregarExterna([FuenteDatoPlantilla.CentroNombre]), cadena[0].Id, _centroDeOtro.Id);
        _centros.ListaCentros.Add(_centroDeOtro);

        (await FiltrarAsync([cadena[2].Id], Guid.NewGuid())).Should().BeEquivalentTo(seSigue ? new[] { cadena[2].Id } : []);
        (await FiltrarAsync(cadena.Select(d => d.Id), Guid.NewGuid())).Should().BeEquivalentTo(seSigue ? cadena.Select(d => d.Id) : [cadena[0].Id]);
        (await FiltrarAsync([cadena[2].Id], _centroDeOtro.ClienteId)).Should().BeEmpty("hacia su propio Cliente empresarial sí va");
    }

    [Fact]
    public async Task La_renovacion_de_uno_que_vale_para_todos_vale_para_todos()
    {
        var cadena = CadenaDeTres(MotivoSustitucionDocumento.Renovacion);
        GenerarCon(_plantillas.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni]), cadena[0].Id, _centroDeOtro.Id);
        _centros.ListaCentros.Add(_centroDeOtro);

        (await FiltrarAsync([cadena[2].Id], Guid.NewGuid())).Should().BeEmpty();
    }

    /// <summary>Sin Centro no hay de dónde sacar sus datos, pero el impreso atado es suyo igual.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Generado_sin_Centro_con_una_plantilla_atada_solo_va_a_su_Cliente_empresarial(bool atadaAlCentro)
    {
        _centros.ListaCentros.Add(_centroDeOtro);
        GenerarCon(_plantillas.AgregarExterna([], atadaAlCentro ? _centroDeOtro.Id : null, atadaAlCentro ? null : _centroDeOtro.ClienteId), _documentoId, null);

        (await FiltrarAsync([_documentoId], Guid.NewGuid())).Should().Contain(_documentoId);
        (await FiltrarAsync([_documentoId], null)).Should().Contain(_documentoId);
        (await FiltrarAsync([_documentoId], _centroDeOtro.ClienteId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Generado_sin_Centro_con_una_plantilla_sin_atar_vale_para_todos_aunque_tenga_campos_de_Centro()
    {
        GenerarCon(_plantillas.AgregarExterna([FuenteDatoPlantilla.CentroNombre]), _documentoId, null);

        (await FiltrarAsync([_documentoId], Guid.NewGuid())).Should().BeEmpty("ese campo salió vacío");
    }

    private async Task<IReadOnlySet<Guid>> FiltrarAsync(IEnumerable<Guid> ids, Guid? destino) => (await DocumentosHechosParaOtroCliente.FiltrarAsync(
        _plantillas, _centros, _trabajadores, _documentos, _centroDeOtro.TenantId, ids, destino, CancellationToken.None)).Ajenos;

    private void GenerarCon(Guid versionId, Guid documentoId, Guid? centroId) => _plantillas.ListaDocumentosGenerados.Add(new DocumentoGenerado(
        versionId, documentoId, "{}", Guid.NewGuid(), DateTime.UtcNow, _trabajador.Id, _trabajador.EmpresaId, centroId));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_casilla_opcional_solo_crea_duda_si_hay_otra_obligatoria(bool obligatoria)
    {
        var version = _plantillas.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni]);
        if (obligatoria)
            _plantillas.ListaPlantillasElemento.Add(new PlantillaElemento(
                version, TipoElementoPlantilla.Firma, 2, 0, 0, 10, 10, "Obligatoria",
                obligatorio: true, rolFirmante: RolFirmantePlantilla.Trabajador));
        GenerarCon(version, _documentoId, null);
        Task<ControlSalidaDocumento> Consultar() => DocumentosHechosParaOtroCliente.FiltrarAsync(
            _plantillas, _centros, _trabajadores, _documentos, _centroDeOtro.TenantId, [_documentoId], null, default);

        (await Consultar()).FaltaFirma(_documentoId).Should().Be(obligatoria);
        _documentos.ListaFirmasEnCampoDocumento.Add(new FirmaEnCampoDocumento(
            _documentoId, Guid.NewGuid(), "Nora", "Usuario", DateTime.UtcNow, null, new string('a', 64)));
        var control = await Consultar();
        control.FaltaFirma(_documentoId).Should().BeFalse();
        (control.RevisionDe(_documentoId) is not null).Should().Be(obligatoria);
    }

    [Theory]
    [InlineData(RolFirmantePlantilla.Trabajador, false, null)]
    [InlineData(RolFirmantePlantilla.Gestor, false, null)]
    [InlineData(RolFirmantePlantilla.Trabajador, true, "varias")]
    [InlineData(RolFirmantePlantilla.ResponsableEmpresa, false, "externa")]
    [InlineData(RolFirmantePlantilla.RepresentanteLegal, false, "externa")]
    [InlineData(RolFirmantePlantilla.Otro, false, "rol")]
    public async Task La_renovacion_exige_acto_propio_y_avisa_si_no_puede_acreditar_todas_las_firmas(
        RolFirmantePlantilla rol, bool varias, string? motivo)
    {
        var cadena = CadenaDeTres(MotivoSustitucionDocumento.Renovacion);
        var version = _plantillas.ConFirmaObligatoria(rol);
        if (varias)
            _plantillas.ListaPlantillasElemento.Add(new PlantillaElemento(
                version, TipoElementoPlantilla.Firma, 2, 0, 0, 10, 10, "Segunda firma", obligatorio: true, rolFirmante: rol));
        GenerarCon(version, cadena[0].Id, null);

        void Firmar(Documento documento) => _documentos.ListaFirmasEnCampoDocumento.Add(new FirmaEnCampoDocumento(
            documento.Id, Guid.NewGuid(), "Nora", "Usuario", DateTime.UtcNow, null, new string('a', 64)));
        Task<ControlSalidaDocumento> Consultar() => DocumentosHechosParaOtroCliente.FiltrarAsync(
            _plantillas, _centros, _trabajadores, _documentos, _centroDeOtro.TenantId, [cadena[2].Id], null, CancellationToken.None);

        Firmar(cadena[0]);
        (await Consultar()).FaltaFirma(cadena[2].Id).Should().BeTrue();
        Firmar(cadena[2]);
        var control = await Consultar();
        control.FaltaFirma(cadena[2].Id).Should().BeFalse();
        var revision = control.RevisionDe(cadena[2].Id);
        if (motivo is null) revision.Should().BeNull();
        else revision!.Mensaje.Should().Contain(motivo);
        var portal = await new ConsultaFirmaPortal(_plantillas, _centros, _trabajadores, _documentos,
            new TenantActualFijoFalso(_centroDeOtro.TenantId)).ConsultarAsync(cadena[2].Id, default);
        (portal.RevisionDe(cadena[2].Id)?.Referencia).Should().Be(revision?.Referencia);
        portal.FaltaFirma(cadena[2].Id).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, true, true, EstadoFirmaPdf.Valida, true)]
    [InlineData(true, true, true, EstadoFirmaPdf.Valida, false)]
    [InlineData(false, false, true, EstadoFirmaPdf.Valida, false)]
    [InlineData(false, true, false, EstadoFirmaPdf.Valida, false)]
    [InlineData(false, true, true, EstadoFirmaPdf.Invalida, false)]
    public async Task La_firma_digital_personal_de_la_copia_completa_requiere_confirmacion(
        bool sello, bool conOriginal, bool completa, EstadoFirmaPdf estado, bool revisar)
    {
        var cadena = CadenaDeTres(MotivoSustitucionDocumento.Renovacion);
        GenerarCon(_plantillas.ConFirmaObligatoria(), cadena[0].Id, null);
        var id = cadena[2].Id;
        _documentos.ListaFirmasDigitalesDocumento.Add(new FirmaDigitalDocumento(id, 0, estado, true,
            ComprobacionRevocacion.ComprobadaEnLinea, "Emisor", "123", sello, null, null, null, false, completa, null));
        _documentos.ListaVerificacionesDocumentoOficial.Add(new VerificacionDocumentoOficial(id,
            PerfilDocumentoOficial.Ita, NivelConfianzaDocumental.FirmaValida, null, null, null, null, null,
            ResultadoCotejoDocumentoOficial.NoAplicable, DecisionValidacionOficial.RevisionRequerida, "Revisión",
            conOriginal ? [1, 2, 3] : null));

        var control = await new ConsultaFirmaPortal(_plantillas, _centros, _trabajadores, _documentos,
            new TenantActualFijoFalso(_centroDeOtro.TenantId)).ConsultarAsync(id, default);
        control.FaltaFirma(id).Should().Be(!revisar);
        (control.RevisionDe(id) is not null).Should().Be(revisar);
        if (!revisar) return;
        control.RevisionDe(id)!.Mensaje.Should().Contain("firma digital");
        var huella = control.Firmas[id]!.Huella;
        (await FirmaParaSalida.CoincideAsync(new MemoryStream([1, 2, 3]), huella, default)).Should().BeTrue();
        (await FirmaParaSalida.CoincideAsync(new MemoryStream([1, 2, 4]), huella, default)).Should().BeFalse();
    }

    [Fact]
    public async Task Dos_firmas_validas_del_mismo_Documento_no_cubren_otro_del_lote()
    {
        var otro = Guid.NewGuid();
        var sinVerificacionPropia = Guid.NewGuid();
        var ajeno = Guid.NewGuid();
        foreach (var id in new[] { _documentoId, otro, sinVerificacionPropia })
            _documentos.ListaVerificacionesDocumentoOficial.Add(new VerificacionDocumentoOficial(id,
                PerfilDocumentoOficial.Ita, NivelConfianzaDocumental.FirmaValida, null, null, null, null, null,
                ResultadoCotejoDocumentoOficial.NoAplicable, DecisionValidacionOficial.RevisionRequerida, "Revisión", [1, 2, 3]));
        TenantDeEntidad.Fijar(_documentos.ListaVerificacionesDocumentoOficial.Single(v => v.DocumentoId == sinVerificacionPropia), ajeno);
        for (var i = 0; i < 2; i++)
            _documentos.ListaFirmasDigitalesDocumento.Add(new FirmaDigitalDocumento(_documentoId, i, EstadoFirmaPdf.Valida, true,
                ComprobacionRevocacion.ComprobadaEnLinea, "Emisor", "123", false, null, null, null, false, true, null));

        foreach (var id in new[] { otro, sinVerificacionPropia })
            _documentos.ListaFirmasDigitalesDocumento.Add(TenantDeEntidad.Fijar(new FirmaDigitalDocumento(id, 0,
                EstadoFirmaPdf.Valida, true, ComprobacionRevocacion.ComprobadaEnLinea, "Emisor", "123", false,
                null, null, null, false, true, null), id == otro ? ajeno : _centroDeOtro.TenantId));

        var firmas = await FirmaParaSalida.ComprobarAsync(_documentos, _centroDeOtro.TenantId,
            new Dictionary<Guid, string?> { [_documentoId] = null, [otro] = null, [sinVerificacionPropia] = null }, [], null, default);

        firmas[_documentoId].Should().NotBeNull();
        firmas[otro].Should().BeNull();
        firmas[sinVerificacionPropia].Should().BeNull();
    }

    private Documento[] CadenaDeTres(MotivoSustitucionDocumento motivo)
    {
        var tipoId = Guid.NewGuid();
        var cadena = Enumerable.Range(0, 3)
            .Select(i => Documento.DeTrabajador(_trabajador.Id, tipoId, new DateOnly(2026, 1, 1 + i), VigenciaDocumento.NoCaduca)).ToArray();
        cadena[0].SustituirPor(cadena[1], motivo, DateTime.UtcNow);
        cadena[1].SustituirPor(cadena[2], motivo, DateTime.UtcNow);
        _documentos.ListaDocumentos.AddRange(cadena);
        return cadena;
    }

    /// <summary>Renovado desde dos plantillas distintas: basta con que una generación pueda llevar los datos.</summary>
    [Fact]
    public async Task Con_dos_generaciones_del_mismo_Documento_manda_la_que_lleva_datos()
    {
        (await SeApartaAsync(_plantillas.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni]))).Should().BeFalse("control");
        (await SeApartaAsync(_plantillas.AgregarExterna([FuenteDatoPlantilla.CentroNombre]))).Should().BeTrue();
    }
}
