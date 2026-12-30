using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.ConfirmarSubidaDesdeExtension;
using CaeManager.Application.Documentos.Queries.PrepararEntregaArchivoExtension;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Plantillas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// Antes de que el archivo salga hacia una plataforma CAE de terceros, el servidor comprueba por sí mismo la cartera, el
/// estado, el kill switch y el portal: nada de esto depende de lo que la extensión diga haber mirado.
/// </summary>
public class PrepararEntregaArchivoExtensionQueryHandlerTests
{
    private const string Portal = "app.dokify.net";
    private static readonly Guid TrabajadorId = Guid.NewGuid();

    private sealed record Escenario(
        Documento Documento, AcreditacionDocumentoPlataforma Acreditacion, PrepararEntregaArchivoExtensionQueryHandler Manejador)
    {
        public Task<CaeManager.Domain.Common.Result<EntregaArchivoExtensionDto>> PedirAsync(string? portal = Portal) =>
            Manejador.Handle(new PrepararEntregaArchivoExtensionQuery(Acreditacion.Id, portal), CancellationToken.None);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task Una_copia_caducada_se_puede_preparar_con_aviso_y_la_que_vence_hoy_no_lo_necesita(int dias)
    {
        var escenario = Crear();
        var hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();
        escenario.Documento.CorregirVigencia(hoy.AddDays(-30), VigenciaDocumento.VenceEl(hoy.AddDays(dias)));
        var resultado = await escenario.PedirAsync();
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.CaducadaEl.Should().Be(dias < 0 ? hoy.AddDays(dias) : null);
    }

    private static Escenario Crear(
        Action<AcreditacionDocumentoPlataforma>? preparar = null, bool proveedorActivo = true, Func<Guid, AlcanceDatosServiceFalso>? alcance = null,
        bool canalPorCorreo = false, ModalidadGestionCae? gestion = null, bool documentoOperativo = true,
        GeneradoPara generadoPara = GeneradoPara.Nadie, DestinatarioDocumento? destinatario = null, bool firmaObligatoria = false, int? plazoMeses = null, bool externaFirmada = false)
    {
        var documento = Documento.DeTrabajador(TrabajadorId, Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca,
            destinatario: destinatario);
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Almacén Norte");
        if (gestion is { } modalidad)
            centro.EstablecerGestionCae(modalidad);
        var proveedor = new ProveedorPlataformaCae("dokify", "Dokify", activo: proveedorActivo);
        var canal = canalPorCorreo
            ? CanalGestionDocumental.PorEmail(centro.Id, "Por correo", "cae@example.test", null)
            : CanalGestionDocumental.DePlataforma(centro.Id, "Portal principal", proveedor.Id, null, null, null);
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
        preparar?.Invoke(acreditacion);

        var documentoRepositorio = new DocumentoRepositorioFalso();
        documentoRepositorio.Agregar(documento);
        var acreditacionRepositorio = new AcreditacionDocumentoPlataformaRepositorioFalso();
        acreditacionRepositorio.Agregar(acreditacion);
        var centrosContext = new CentrosQueryContextFalso();
        centrosContext.ListaCentros.Add(centro);
        centrosContext.ListaCanalesGestionDocumental.Add(canal);
        var proveedoresContext = new ProveedoresPlataformaCaeQueryContextFalso();
        proveedoresContext.ListaProveedores.Add(proveedor);
        proveedoresContext.ListaDominios.Add(new DominioProveedorPlataformaCae(proveedor.Id, "dokify.net"));
        var documentosContext = new DocumentosQueryContextFalso();
        if (documentoOperativo)
            documentosContext.ListaDocumentos.Add(documento);
        var plantillasContext = new PlantillasQueryContextFalso();
        if (externaFirmada)
        {
            plantillasContext.ListaDocumentosGenerados.Add(new DocumentoGenerado(
                plantillasContext.ConFirmaObligatoria(RolFirmantePlantilla.RepresentanteLegal), documento.Id, "{}", Guid.NewGuid(),
                DateTime.UtcNow, trabajadorId: TrabajadorId));
            documentosContext.ListaFirmasEnCampoDocumento.Add(new FirmaEnCampoDocumento(
                documento.Id, Guid.NewGuid(), "Ana", "Usuario", DateTime.UtcNow, null, new string('a', 64)));
        }
        if (firmaObligatoria)
            plantillasContext.ListaDocumentosGenerados.Add(new DocumentoGenerado(
                plantillasContext.ConFirmaObligatoria(), documento.Id, "{}", Guid.NewGuid(), DateTime.UtcNow, trabajadorId: TrabajadorId));
        if (generadoPara != GeneradoPara.Nadie)
        {
            var hechoPara = generadoPara switch
            {
                GeneradoPara.SuCentro => centro,
                GeneradoPara.OtroCliente or GeneradoPara.OtroClienteSinSusDatos => new Centro(Guid.NewGuid(), centro.EmpresaId, "Planta de otro"),
                _ => new Centro(centro.ClienteId, centro.EmpresaId, "Almacén Sur"),
            };
            if (generadoPara is not (GeneradoPara.SuCentro or GeneradoPara.CentroIlegible))
                centrosContext.ListaCentros.Add(hechoPara);
            plantillasContext.ListaDocumentosGenerados.Add(new DocumentoGenerado(
                generadoPara == GeneradoPara.OtroClienteSinSusDatos ? plantillasContext.AgregarExterna([FuenteDatoPlantilla.TrabajadorDni]) : Guid.NewGuid(),
                documento.Id, "{}", Guid.NewGuid(), DateTime.UtcNow, trabajadorId: TrabajadorId, centroId: hechoPara.Id));
        }

        var tipos = new TiposDocumentoQueryContextFalso();
        if (plazoMeses is not null)
            tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(documento.TipoDocumentoId, centro.Id, periodicidadEspecialMeses: plazoMeses));

        return new Escenario(documento, acreditacion, new PrepararEntregaArchivoExtensionQueryHandler(
            acreditacionRepositorio, documentoRepositorio, alcance?.Invoke(centro.Id) ?? new AlcanceDatosServiceFalso(), new ProyectosQueryContextFalso(),
            centrosContext, proveedoresContext, documentosContext,
            new DestinoDeEntregaEnCanal(centrosContext, plantillasContext, new TrabajadoresQueryContextFalso(), documentosContext, tipos)));
    }

    [Fact]
    public async Task La_extension_avisa_tambien_si_solo_ha_vencido_para_el_Centro_del_canal()
    {
        var escenario = Crear(plazoMeses: 1);
        var hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();
        var emision = hoy.AddDays(-60);
        escenario.Documento.CorregirVigencia(emision, VigenciaDocumento.VenceEl(hoy.AddDays(90)));
        (await escenario.PedirAsync()).Valor.CaducadaEl.Should().Be(emision.AddMonths(1));
    }

    [Fact]
    public async Task La_extension_recibe_la_duda_de_firma_junto_con_la_caducidad_del_Centro()
    {
        var escenario = Crear(plazoMeses: 1, externaFirmada: true);
        var hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();
        escenario.Documento.CorregirVigencia(hoy.AddDays(-60), VigenciaDocumento.VenceEl(hoy.AddDays(90)));
        var resultado = await escenario.PedirAsync();
        resultado.Valor.Revision!.Mensaje.Should().Contain("externa");
        resultado.Valor.CaducadaEl.Should().NotBeNull();
    }

    [Fact]
    public async Task La_extension_no_recibe_ticket_para_un_generado_pendiente_de_firma()
    {
        var resultado = await Crear(firmaObligatoria: true).PedirAsync();
        resultado.Error.Codigo.Should().Be(PrepararEntregaArchivoExtensionQueryHandler.CodigoFirmaPendiente);
    }

    public enum GeneradoPara { Nadie, SuCentro, OtroCentroSuyo, OtroCliente, OtroClienteSinSusDatos, CentroIlegible }

    [Theory]
    [InlineData(GeneradoPara.OtroCliente, false)]
    [InlineData(GeneradoPara.CentroIlegible, false)]
    [InlineData(GeneradoPara.SuCentro, true)]
    [InlineData(GeneradoPara.OtroCentroSuyo, true)]
    [InlineData(GeneradoPara.OtroClienteSinSusDatos, true)]
    public async Task Un_documento_generado_para_otro_Cliente_empresarial_no_se_entrega_a_este_portal(GeneradoPara para, bool seEntrega)
    {
        var resultado = await Crear(generadoPara: para).PedirAsync();

        resultado.EsExitoso.Should().Be(seEntrega);
        if (!seEntrega)
            resultado.Error.Codigo.Should().Be(PrepararEntregaArchivoExtensionQueryHandler.CodigoHechoParaOtroCliente);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_documento_hecho_para_un_Tenant_TCE_no_se_entrega_a_ningun_portal(bool deCentro)
    {
        var destino = new DestinatarioDocumento(Guid.NewGuid(), deCentro ? Guid.NewGuid() : null);
        var resultado = await Crear(destinatario: destino).PedirAsync();

        resultado.EsFallido.Should().BeTrue("una acreditación suya, de donde venga, no lo saca hacia una plataforma de terceros");
        resultado.Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
    }

    [Fact]
    public async Task Pendiente_visible_en_su_portal_devuelve_el_documento_y_el_host_normalizado()
    {
        var e = Crear();

        var resultado = await e.PedirAsync("https://App.Dokify.net/subir?x=1");

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        resultado.Valor.DocumentoId.Should().Be(e.Documento.Id);
        resultado.Valor.HostPortal.Should().Be("app.dokify.net");
    }

    [Fact]
    public async Task Fuera_de_la_Asignacion_de_Cartera_es_no_encontrada()
    {
        var e = Crear(alcance: _ => new AlcanceDatosServiceFalso(centroIdsParaGestion: [Guid.NewGuid()]));

        var resultado = await e.PedirAsync();

        resultado.Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
    }

    [Fact]
    public async Task Dentro_de_la_Asignacion_de_Cartera_se_entrega()
    {
        var e = Crear(alcance: centroId => new AlcanceDatosServiceFalso(centroIdsParaGestion: [centroId]));

        (await e.PedirAsync()).EsExitoso.Should().BeTrue("control positivo de la prueba anterior");
    }

    [Fact]
    public async Task Un_Documento_fuera_del_alcance_aunque_el_Centro_este_en_cartera_es_no_encontrada()
    {
        var fuera = Crear(alcance: centroId => new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, trabajadorIdsVisibles: [Guid.NewGuid()], centroIdsParaGestion: [centroId]));
        var dentro = Crear(alcance: centroId => new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, trabajadorIdsVisibles: [TrabajadorId], centroIdsParaGestion: [centroId]));

        (await fuera.PedirAsync()).Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
        (await dentro.PedirAsync()).EsExitoso.Should().BeTrue("control positivo: solo cambia el Trabajador visible");
    }

    public static TheoryData<EstadoAcreditacion> EstadosNoPendientes => new()
    {
        EstadoAcreditacion.Subida, EstadoAcreditacion.Aceptada, EstadoAcreditacion.Rechazada,
    };

    [Theory]
    [MemberData(nameof(EstadosNoPendientes))]
    public async Task Lo_que_ya_no_esta_pendiente_de_subir_es_no_encontrada(EstadoAcreditacion estado)
    {
        var e = Crear(a =>
        {
            switch (estado)
            {
                case EstadoAcreditacion.Subida: a.MarcarSubida(); break;
                case EstadoAcreditacion.Aceptada: a.MarcarSubida(); a.MarcarAceptada(VigenciaEnPlataforma.NoVenceAqui); break;
                default: a.Rechazar(CausaRechazoAcreditacion.Ilegible, "Firma ilegible", DateTime.UtcNow); break;
            }
        });

        e.Acreditacion.Estado.Should().Be(estado, "precondición de la prueba");
        (await e.PedirAsync()).Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
    }

    [Fact]
    public async Task Un_canal_que_no_es_de_plataforma_es_no_encontrada()
    {
        var e = Crear(canalPorCorreo: true);

        (await e.PedirAsync()).Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
    }

    [Fact]
    public async Task Un_Centro_sin_gestion_CAE_es_no_encontrada()
    {
        var e = Crear(gestion: ModalidadGestionCae.SinGestionCae);

        (await e.PedirAsync()).Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
    }

    [Fact]
    public async Task Un_Documento_que_ya_no_es_operativo_es_no_encontrada()
    {
        var e = Crear(documentoOperativo: false);

        (await e.PedirAsync()).Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
    }

    [Fact]
    public async Task Con_el_conector_apagado_no_se_entrega()
    {
        var e = Crear(proveedorActivo: false);

        (await e.PedirAsync()).Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoConectorInactivo);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Sin_portal_declarado_no_se_entrega(string? portal)
    {
        var e = Crear();

        (await e.PedirAsync(portal)).Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalNoDeclarado);
    }

    [Theory]
    [InlineData("app.nalandaglobal.com")]
    [InlineData("notdokify.net")]
    public async Task En_el_portal_de_otra_plataforma_no_se_entrega_y_nombra_la_correcta(string portal)
    {
        var e = Crear();

        var resultado = await e.PedirAsync(portal);

        resultado.Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalAjeno);
        resultado.Error.Mensaje.Should().Contain("Dokify");
    }
}
