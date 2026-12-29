using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Commands.ConfirmarSubidaDesdeExtension;
using CaeManager.Application.Documentos.Commands.MarcarAcreditacionSubida;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// «Lo he enviado» de la extensión (incremento E1): la confirmación deja la acreditación Subida con un cambio de estado
/// de origen Extensión, con su autor y su fecha, y ese cambio se puede deshacer desde la extensión.
/// </summary>
public class ConfirmarSubidaDesdeExtensionCommandHandlerTests
{
    private static readonly Guid UsuarioId = Guid.NewGuid();

    /// <summary>El host de la pestaña que declara la extensión: subdominio del dominio sembrado para el Proveedor.</summary>
    private const string Portal = "app.dokify.net";

    private sealed class Escenario
    {
        public required Documento Documento { get; init; }
        public required AcreditacionDocumentoPlataforma Acreditacion { get; init; }
        public required UnitOfWorkFalso UnitOfWork { get; init; }
        public required ConfirmarSubidaDesdeExtensionCommandHandler Confirmar { get; init; }
        public required DeshacerSubidaDesdeExtensionCommandHandler Deshacer { get; init; }
        public required ConfirmarSubidaDesdeExtensionCommandHandler Registrar { get; init; }

        public void Renovar() => Documento.SustituirPor(
            Documento.DeTrabajador(Documento.TrabajadorId!.Value, Documento.TipoDocumentoId, new DateOnly(2026, 2, 1), VigenciaDocumento.NoCaduca),
            MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
    }

    private static Escenario Crear(
        Action<AcreditacionDocumentoPlataforma>? preparar = null, bool proveedorActivo = true,
        AlcanceDatosServiceFalso? alcance = null, string[]? dominios = null, bool canalSinProveedor = false,
        Action<ProveedoresPlataformaCaeQueryContextFalso>? ampliarCatalogo = null)
    {
        var documento = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);
        var proveedor = new ProveedorPlataformaCae("dokify", "Dokify", activo: proveedorActivo);
        var canal = canalSinProveedor
            // Un canal que no es de Plataforma (por correo) no lleva Proveedor de catálogo.
            ? CanalGestionDocumental.PorEmail(Guid.NewGuid(), "Por correo", "cae@example.test", null)
            : CanalGestionDocumental.DePlataforma(Guid.NewGuid(), "Portal principal", proveedor.Id, null, null, null);
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
        preparar?.Invoke(acreditacion);

        var documentoRepositorio = new DocumentoRepositorioFalso();
        documentoRepositorio.Agregar(documento);
        var acreditacionRepositorio = new AcreditacionDocumentoPlataformaRepositorioFalso();
        acreditacionRepositorio.Agregar(acreditacion);
        var centrosContext = new CentrosQueryContextFalso();
        centrosContext.ListaCanalesGestionDocumental.Add(canal);
        var proveedoresContext = new ProveedoresPlataformaCaeQueryContextFalso();
        proveedoresContext.ListaProveedores.Add(proveedor);
        foreach (var dominio in dominios ?? ["dokify.net"])
            proveedoresContext.ListaDominios.Add(new DominioProveedorPlataformaCae(proveedor.Id, dominio));
        ampliarCatalogo?.Invoke(proveedoresContext);
        var unitOfWork = new UnitOfWorkFalso();
        alcance ??= new AlcanceDatosServiceFalso();

        return new Escenario
        {
            Documento = documento,
            Acreditacion = acreditacion,
            UnitOfWork = unitOfWork,
            Confirmar = new ConfirmarSubidaDesdeExtensionCommandHandler(
                acreditacionRepositorio, documentoRepositorio, alcance, new ProyectosQueryContextFalso(),
                centrosContext, proveedoresContext, new CurrentUserServiceFalso(UsuarioId), unitOfWork),
            Deshacer = new DeshacerSubidaDesdeExtensionCommandHandler(
                acreditacionRepositorio, documentoRepositorio, alcance, new ProyectosQueryContextFalso(), centrosContext, unitOfWork),
            Registrar = new ConfirmarSubidaDesdeExtensionCommandHandler(
                acreditacionRepositorio, documentoRepositorio, alcance, new ProyectosQueryContextFalso(),
                centrosContext, proveedoresContext, new CurrentUserServiceFalso(UsuarioId), unitOfWork),
        };
    }

    [Fact]
    public async Task Al_cambiar_de_portal_tras_renovar_se_puede_volver_para_anotar_el_envio_anterior()
    {
        var e = Crear();
        var version = e.Acreditacion.Version;
        e.Renovar();

        var ajeno = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(
            e.Acreditacion.Id, version, "app.nalandaglobal.com"), CancellationToken.None);
        ajeno.Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalAjeno);
        e.UnitOfWork.VecesGuardado.Should().Be(0);

        var envio = new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, version, Portal);
        var vuelta = await e.Confirmar.Handle(envio, CancellationToken.None);
        vuelta.Error.Codigo.Should().Be(DocumentoEnHistorial.Codigo);
        var registro = await e.Registrar.Handle(new RegistrarEnvioDeVersionSustituidaCommand(envio), CancellationToken.None);
        registro.Valor.Should().BeTrue();
        e.Acreditacion.CambiosEstado.Should().ContainSingle();
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        e.Acreditacion.Version.Should().Be(version);
        e.UnitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task El_envio_de_la_version_renovada_queda_en_su_historial_sin_cambiar_nada_y_una_sola_vez()
    {
        var e = Crear();
        e.Renovar();
        var version = e.Acreditacion.Version;
        var orden = new RegistrarEnvioDeVersionSustituidaCommand(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, version, Portal));

        var primera = await e.Registrar.Handle(orden, CancellationToken.None);
        var repetida = await e.Registrar.Handle(orden, CancellationToken.None);

        primera.Valor.Should().BeTrue();
        repetida.Valor.Should().BeFalse("ya constaba");
        var cambio = e.Acreditacion.CambiosEstado.Should().ContainSingle().Subject;
        cambio.Nota.Should().Be(AcreditacionDocumentoPlataforma.NotaEnvioDeVersionSustituida);
        cambio.Origen.Should().Be(OrigenCambioEstadoAcreditacion.Extension);
        cambio.UsuarioId.Should().Be(UsuarioId);
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        e.Acreditacion.Version.Should().Be(version);
        e.Acreditacion.UltimoCambioEstadoAManoId.Should().BeNull("no hay nada que deshacer");
        e.UnitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData(false, false, Portal)]
    [InlineData(true, true, Portal)]
    [InlineData(true, false, "app.ajeno.example")]
    [InlineData(true, false, null)]
    public async Task No_queda_constancia_si_sigue_vigente_o_no_es_lo_que_se_entrego(bool renovado, bool otraVersion, string? portal)
    {
        var e = Crear();
        if (renovado) e.Renovar();

        var resultado = await e.Registrar.Handle(new RegistrarEnvioDeVersionSustituidaCommand(
            new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, otraVersion ? Guid.NewGuid() : e.Acreditacion.Version, portal)), CancellationToken.None);

        resultado.Valor.Should().BeFalse();
        e.Acreditacion.CambiosEstado.Should().BeEmpty();
        e.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(true, ConfirmarSubidaDesdeExtensionCommandHandler.CodigoVersionNoDeclarada)]
    [InlineData(false, ConcurrenciaOptimista.CodigoConflicto)]
    public async Task Sin_la_version_de_la_lista_o_con_una_anterior_no_se_anota(bool sinVersion, string codigo)
    {
        var e = Crear();
        var version = sinVersion ? Guid.Empty : Guid.NewGuid();

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, version, Portal), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(codigo);
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        e.UnitOfWork.VecesGuardado.Should().Be(0);

        // El rechazo no gasta nada: con la versión vigente el mismo envío se anota.
        (await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None))
            .EsExitoso.Should().BeTrue();
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Subida);
    }

    [Fact]
    public async Task Lo_he_enviado_deja_subida_con_un_cambio_de_origen_extension()
    {
        var e = Crear();

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Subida);
        var cambio = e.Acreditacion.CambiosEstado.Should().ContainSingle().Subject;
        cambio.Origen.Should().Be(OrigenCambioEstadoAcreditacion.Extension);
        cambio.EstadoAnterior.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        cambio.Estado.Should().Be(EstadoAcreditacion.Subida);
        cambio.UsuarioId.Should().Be(UsuarioId);
        resultado.Valor.CambioId.Should().Be(cambio.Id);
        resultado.Valor.Version.Should().Be(e.Acreditacion.Version);
        e.Acreditacion.UltimoCambioEstadoAManoId.Should().Be(cambio.Id, "la anotación de Centro 360 describe este cambio");
        e.UnitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Una_rechazada_sin_version_nueva_no_se_confirma()
    {
        var e = Crear(a => a.Rechazar(CausaRechazoAcreditacion.Ilegible, "Firma ilegible", DateTime.UtcNow));

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(MarcarAcreditacionSubidaCommandHandler.CodigoRechazadaSinVersionNueva);
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Rechazada);
        e.Acreditacion.CambiosEstado.Should().BeEmpty();
        e.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Se validó en TALVEG entre que la extensión puso el archivo y la persona confirma: conserva el estado, la fecha y el
    /// historial.
    /// </summary>
    [Fact]
    public async Task Una_ya_validada_conserva_su_estado_y_su_vigencia()
    {
        var vigencia = VigenciaEnPlataforma.VenceEl(new DateOnly(2027, 3, 14));
        var e = Crear(a => { a.MarcarSubida(); a.MarcarAceptada(vigencia); });

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None);

        resultado.Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoYaValidada);
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Aceptada);
        e.Acreditacion.Vigencia.Should().Be(vigencia);
        e.Acreditacion.CambiosEstado.Should().BeEmpty();
        e.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Con_el_conector_inactivo_no_se_confirma()
    {
        var e = Crear(proveedorActivo: false);

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoConectorInactivo);
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        e.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData("dokify.net")]
    [InlineData("app.dokify.net")]
    [InlineData("ACME.Dokify.NET")]
    [InlineData("https://acme.dokify.net/subir?x=1")]
    public async Task Se_confirma_en_el_portal_de_la_plataforma_del_canal(string portal)
    {
        var e = Crear();

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, portal), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Subida);
        e.UnitOfWork.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData("app.nalandaglobal.com")]            // el caso real: documento de Dokify anotado desde el portal de Nalanda
    [InlineData("notdokify.net")]                    // acaba igual, pero no es subdominio (falta el punto)
    [InlineData("dokify.net.evil.test")]             // el dominio como prefijo no vale
    [InlineData("https://dokify.net@evil.test/")]    // el host real es lo que hay tras la arroba
    [InlineData("app.dokify.net.")]                  // punto final: no se normaliza, falla cerrado
    public async Task No_se_confirma_en_el_portal_de_otra_plataforma(string portal)
    {
        var e = Crear();

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, portal), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalAjeno);
        resultado.Error.Mensaje.Should().Contain("Plataforma CAE Dokify", "el detalle nombra la Plataforma CAE del catálogo a la que sí pertenece el documento");
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        e.Acreditacion.CambiosEstado.Should().BeEmpty();
        e.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_detalle_de_portal_ajeno_solo_lleva_el_nombre_de_la_plataforma_del_catalogo()
    {
        var e = Crear();

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, "app.nalandaglobal.com"), CancellationToken.None);

        resultado.Error.Mensaje.Should().Be(
            "Este documento es de otra Plataforma CAE: debe subirse en la Plataforma CAE Dokify, no se puede anotar como enviado en este portal.");
        resultado.Error.Mensaje.Should().NotContain(e.Acreditacion.Id.ToString()).And.NotContain(e.Documento.Id.ToString());
    }

    [Fact]
    public async Task Un_dominio_compartido_con_otro_proveedor_se_acepta_si_pertenece_al_de_la_acreditacion()
    {
        // Caso sintético: Twind posee app.twind.io y ctaima.com (en la siembra ctaima.com es solo de Twind). Un
        // segundo Proveedor (CTAIMA, hipotético) con ctaima.com no cambia lo que el servidor comprueba: que el dominio sea del Proveedor de la acreditación.
        var twindId = Guid.Empty;
        var e = Crear(
            dominios: ["app.twind.io", "ctaima.com"],
            ampliarCatalogo: catalogo =>
            {
                twindId = catalogo.ListaProveedores.Single().Id;
                var ctaima = new ProveedorPlataformaCae("ctaima", "CTAIMA");
                catalogo.ListaProveedores.Add(ctaima);
                catalogo.ListaDominios.Add(new DominioProveedorPlataformaCae(ctaima.Id, "ctaima.com"));
            });

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, "ctaima.com"), CancellationToken.None);

        twindId.Should().NotBe(Guid.Empty);
        resultado.EsExitoso.Should().BeTrue();
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Subida);
    }

    [Fact]
    public async Task Un_dominio_que_solo_es_de_otro_proveedor_no_se_acepta_aunque_comparta_dominios_con_el_de_la_acreditacion()
    {
        // La acreditación es de Twind (app.twind.io, ctaima.com); CTAIMA tiene además ctaimacae.net, que no es de Twind.
        var e = Crear(
            dominios: ["app.twind.io", "ctaima.com"],
            ampliarCatalogo: catalogo =>
            {
                var ctaima = new ProveedorPlataformaCae("ctaima", "CTAIMA");
                catalogo.ListaProveedores.Add(ctaima);
                catalogo.ListaDominios.Add(new DominioProveedorPlataformaCae(ctaima.Id, "ctaima.com"));
                catalogo.ListaDominios.Add(new DominioProveedorPlataformaCae(ctaima.Id, "ctaimacae.net"));
            });

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, "portal.ctaimacae.net"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalAjeno);
        resultado.Error.Mensaje.Should().Contain("Plataforma CAE Dokify").And.NotContain("CTAIMA",
            "el nombre es el del Proveedor del canal de la acreditación, no el dueño del host declarado");
    }
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task La_extension_debe_declarar_el_portal(string? portal)
    {
        var e = Crear();

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, portal), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalNoDeclarado);
        e.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_proveedor_sin_dominios_en_el_catalogo_no_admite_ningun_portal()
    {
        var e = Crear(dominios: []);

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalAjeno);
        e.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Un_canal_sin_proveedor_de_catalogo_no_admite_ningun_portal()
    {
        var e = Crear(canalSinProveedor: true);

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConfirmarSubidaDesdeExtensionCommandHandler.CodigoPortalAjeno);
        resultado.Error.Mensaje.Should().NotContain("Plataforma CAE Dokify", "sin Proveedor en el canal no hay nombre de catálogo que dar");
        e.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Fuera_de_la_cartera_sale_como_no_encontrada()
    {
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [Guid.NewGuid()]);
        var e = Crear(alcance: alcance);

        var resultado = await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
        e.Acreditacion.CambiosEstado.Should().BeEmpty();
        e.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Deshacer_devuelve_el_estado_anterior_y_deja_el_cambio_marcado()
    {
        var e = Crear();
        var confirmado = (await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None)).Valor;

        var resultado = await e.Deshacer.Handle(
            new DeshacerSubidaDesdeExtensionCommand(e.Acreditacion.Id, confirmado.CambioId, confirmado.Version), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.PendienteDeSubir);
        e.Acreditacion.CambiosEstado.Should().ContainSingle().Which.EstaDeshecho.Should().BeTrue("nunca se borra: sigue en el Historial");
        e.UnitOfWork.VecesGuardado.Should().Be(2);
    }

    [Fact]
    public async Task Deshacer_con_una_version_vieja_no_toca_nada()
    {
        var e = Crear();
        var confirmado = (await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None)).Valor;

        var resultado = await e.Deshacer.Handle(
            new DeshacerSubidaDesdeExtensionCommand(e.Acreditacion.Id, confirmado.CambioId, Guid.NewGuid()), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Subida);
    }

    [Fact]
    public async Task Deshacer_fuera_de_la_cartera_sale_como_no_encontrada_y_no_toca_nada()
    {
        var visible = Crear();
        var confirmado = (await visible.Confirmar.Handle(
            new ConfirmarSubidaDesdeExtensionCommand(visible.Acreditacion.Id, visible.Acreditacion.Version, Portal), CancellationToken.None)).Valor;
        // La misma acreditación, ya confirmada, vista ahora por alguien sin ese Trabajador en su cartera.
        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [Guid.NewGuid()]);
        var documentos = new DocumentoRepositorioFalso();
        documentos.Agregar(visible.Documento);
        var acreditaciones = new AcreditacionDocumentoPlataformaRepositorioFalso();
        acreditaciones.Agregar(visible.Acreditacion);
        var unitOfWork = new UnitOfWorkFalso();
        var deshacer = new DeshacerSubidaDesdeExtensionCommandHandler(
            acreditaciones, documentos, fueraDeCartera, new ProyectosQueryContextFalso(), new CentrosQueryContextFalso(), unitOfWork);

        var resultado = await deshacer.Handle(
            new DeshacerSubidaDesdeExtensionCommand(visible.Acreditacion.Id, confirmado.CambioId, confirmado.Version),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Acreditacion.NoEncontrada", "fuera de cartera no se distingue de no existe");
        visible.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Subida);
        visible.Acreditacion.CambiosEstado.Should().ContainSingle().Which.EstaDeshecho.Should().BeFalse();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Si_Centro_360_cambio_el_estado_despues_la_extension_ya_no_lo_deshace()
    {
        var e = Crear();
        var confirmado = (await e.Confirmar.Handle(new ConfirmarSubidaDesdeExtensionCommand(e.Acreditacion.Id, e.Acreditacion.Version, Portal), CancellationToken.None)).Valor;
        e.Acreditacion.CambiarEstadoAMano(
            EstadoAcreditacion.Aceptada, new DateOnly(2026, 10, 25), null, null, UsuarioId, DateTime.UtcNow);

        // Con la versión que recibió la extensión: la acreditación cambió después.
        var conVersionVieja = await e.Deshacer.Handle(
            new DeshacerSubidaDesdeExtensionCommand(e.Acreditacion.Id, confirmado.CambioId, confirmado.Version), CancellationToken.None);
        // Aunque llegara con la versión actual, el cambio de la extensión ya no es el que dejó el estado.
        var conVersionActual = await e.Deshacer.Handle(
            new DeshacerSubidaDesdeExtensionCommand(e.Acreditacion.Id, confirmado.CambioId, e.Acreditacion.Version), CancellationToken.None);

        conVersionVieja.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        conVersionActual.Error.Codigo.Should().Be(DeshacerSubidaDesdeExtensionCommandHandler.CodigoYaNoSePuedeDeshacer);
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Aceptada);
        e.Acreditacion.CambiosEstado.Should().OnlyContain(c => !c.EstaDeshecho);
        e.UnitOfWork.VecesGuardado.Should().Be(1, "solo guardó la confirmación");
    }

    [Fact]
    public async Task Desde_la_extension_no_se_deshace_un_cambio_de_Centro_360()
    {
        CambioEstadoAcreditacionPlataforma? deCentro360 = null;
        var e = Crear(a => deCentro360 = a.CambiarEstadoAMano(
            EstadoAcreditacion.Subida, new DateOnly(2026, 10, 25), null, null, UsuarioId, DateTime.UtcNow));

        var resultado = await e.Deshacer.Handle(
            new DeshacerSubidaDesdeExtensionCommand(e.Acreditacion.Id, deCentro360!.Id, e.Acreditacion.Version), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Acreditacion.NoEncontrada");
        e.Acreditacion.Estado.Should().Be(EstadoAcreditacion.Subida);
        deCentro360.EstaDeshecho.Should().BeFalse();
    }
}
