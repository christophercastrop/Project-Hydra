using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesDelDocumento;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using FluentAssertions;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// D-23 (lienzo «Documentos · listado sin pestañas»): la sección «Plataformas CAE» de la vista rápida de un Documento. Fija qué
/// recibe el DTO desde el servidor según el alcance: el Documento tiene que ser legible, solo cuentan los canales de Plataforma CAE
/// en Centros visibles, y el motivo de rechazo y la dirección del portal solo llegan en Centros que el usuario gestiona. El rol
/// Cliente (usuario de portal) recibe de <c>ObtenerCentroIdsParaGestionAsync</c> la lista vacía, que es lo que aquí simula
/// <c>centroIdsParaGestion: []</c>; que esa lista salga del rol efectivo lo fija <c>AlcanceDatosService</c>, no este handler.
/// </summary>
public class ObtenerAcreditacionesDelDocumentoQueryTests
{
    private sealed class ConfiguracionFalsa : IConfiguracionQueryContext
    {
        public IQueryable<ParametroSistema> ParametrosSistema => new TestAsyncQueryable<ParametroSistema>(new[] { new ParametroSistema(30, 7) }.AsQueryable());
        public IQueryable<PreferenciaDashboardUsuario> PreferenciasDashboardUsuario => Array.Empty<PreferenciaDashboardUsuario>().AsQueryable();
        public IQueryable<FiltroGuardado> FiltrosGuardados => Array.Empty<FiltroGuardado>().AsQueryable();
        public IQueryable<OrdenCajasFicha> OrdenesCajasFicha => Array.Empty<OrdenCajasFicha>().AsQueryable();
        public IQueryable<EstadoAutomatizacion> EstadosAutomatizacion => Array.Empty<EstadoAutomatizacion>().AsQueryable();
    }

    private sealed class Escenario
    {
        public DocumentosQueryContextFalso Documentos { get; } = new();
        public EmpresasQueryContextFalso Empresas { get; } = new();
        public CentrosQueryContextFalso Centros { get; } = new();
        public ProveedoresPlataformaCaeQueryContextFalso Proveedores { get; } = new();
        public Empresa Contratista { get; }
        public Documento Documento { get; }

        public Escenario()
        {
            Contratista = ConEmpresa("Contratista");
            Documento = Documento.DeEmpresa(Contratista.Id, Guid.NewGuid(), new(2026, 1, 1), VigenciaDocumento.NoCaduca);
            Documentos.ListaDocumentos.Add(Documento);
        }

        public ObtenerAcreditacionesDelDocumentoQueryHandler Handler(AlcanceDatosServiceFalso? alcance = null, string? rol = "GestorCae") => new(
            new ConfiguracionFalsa(), Documentos, Empresas, new ProyectosQueryContextFalso(), Centros, Proveedores, alcance ?? new(),
            new CurrentUserServiceFalso(Guid.NewGuid(), rol));

        public Task<AcreditacionesDelDocumentoDto?> LeerAsync(AlcanceDatosServiceFalso? alcance = null, string? rol = "GestorCae") =>
            Handler(alcance, rol).Handle(new ObtenerAcreditacionesDelDocumentoQuery(Documento.Id), default);

        /// <summary>Rechazo anotado a mano desde Centro 360: su motivo queda en el historial de rechazos.</summary>
        public void RechazarAMano(AcreditacionDocumentoPlataforma acreditacion, string motivo)
        {
            acreditacion.CambiarEstadoAMano(EstadoAcreditacion.Rechazada, new DateOnly(2026, 11, 10), motivo, null, Guid.NewGuid(), DateTime.UtcNow);
            Documentos.ListaRechazosAcreditacionDocumentoPlataforma.Add(acreditacion.HistorialRechazos[^1]);
        }

        public Empresa ConEmpresa(string nombre)
        {
            var empresa = new Empresa(nombre);
            Empresas.ListaEmpresas.Add(empresa);
            return empresa;
        }

        public ProveedorPlataformaCae ConPlataforma(string nombre)
        {
            var proveedor = new ProveedorPlataformaCae(nombre.ToLowerInvariant(), nombre);
            Proveedores.ListaProveedores.Add(proveedor);
            return proveedor;
        }

        public Centro ConCentro(Empresa clienteEmpresarial, string nombre)
        {
            var centro = new Centro(clienteEmpresarial.Id, Contratista.Id, nombre);
            Centros.ListaCentros.Add(centro);
            return centro;
        }

        public AcreditacionDocumentoPlataforma Acreditar(Centro centro, ProveedorPlataformaCae? proveedor, string? url = null)
        {
            var canal = proveedor is null
                ? CanalGestionDocumental.PorEmail(centro.Id, "Documentación", "cae@example.com", null)
                : CanalGestionDocumental.DePlataforma(centro.Id, "Documentación", proveedor.Id, url, null, null);
            Centros.ListaCanalesGestionDocumental.Add(canal);
            var acreditacion = new AcreditacionDocumentoPlataforma(Documento.Id, canal.Id);
            Documentos.ListaAcreditacionesDocumentoPlataforma.Add(acreditacion);
            return acreditacion;
        }

        public void Rechazar(AcreditacionDocumentoPlataforma acreditacion, string motivo)
        {
            acreditacion.Rechazar(CausaRechazoAcreditacion.Ilegible, motivo, DateTime.UtcNow);
            Documentos.ListaRechazosAcreditacionDocumentoPlataforma.Add(acreditacion.HistorialRechazos[^1]);
        }
    }

    [Fact]
    public async Task Quien_gestiona_recibe_cada_acreditacion_en_Plataforma_CAE_con_su_contexto_motivo_y_direccion()
    {
        var e = new Escenario();
        var alcor = e.ConEmpresa("Refrigeración Alcor");
        var lasarte = e.ConEmpresa("Aceros Lasarte");
        var norte = e.ConCentro(alcor, "Centro Norte");
        var berriz = e.ConCentro(lasarte, "Nave Berriz");
        var nalanda = e.ConPlataforma("Nalanda");
        var ctaima = e.ConPlataforma("CTAIMA");
        var enNalanda = e.Acreditar(norte, nalanda, "https://nalanda.example/acceso");
        e.Rechazar(enNalanda, "Documento ilegible");
        var enCtaima = e.Acreditar(berriz, ctaima);
        e.Acreditar(norte, proveedor: null); // canal por correo: no es una Plataforma CAE

        var resultado = await e.LeerAsync();

        resultado.Should().NotBeNull();
        resultado!.Acreditaciones.Select(a => a.Id).Should().Equal([enCtaima.Id, enNalanda.Id],
            "por orden de Plataforma CAE y sin el canal por correo");
        var rechazada = resultado.Acreditaciones.Single(a => a.Id == enNalanda.Id);
        rechazada.Version.Should().Be(enNalanda.Version, "es la que devuelve quien anota sobre esta fila");
        rechazada.Should().BeEquivalentTo(new
        {
            ProveedorId = nalanda.Id,
            PlataformaNombre = "Nalanda",
            PlataformaCodigo = "nalanda",
            ClienteEmpresarialNombre = "Refrigeración Alcor",
            CentroNombre = "Centro Norte",
            Estado = EstadoAcreditacion.Rechazada,
            UltimoMotivoRechazo = "Documento ilegible",
            UrlAccesoCanal = "https://nalanda.example/acceso"
        });
        resultado.Acreditaciones.Single(a => a.Id == enCtaima.Id).Should().BeEquivalentTo(new
        {
            ClienteEmpresarialNombre = "Aceros Lasarte",
            CentroNombre = "Nave Berriz",
            Estado = EstadoAcreditacion.PendienteDeSubir,
            UltimoMotivoRechazo = (string?)null,
            UrlAccesoCanal = (string?)null
        });
    }

    /// <summary>
    /// Opción B (Chris, 2026-11-12): el Usuario de Cliente ve el estado de las acreditaciones de los Centros de su Cliente
    /// empresarial, nunca las de otro Cliente empresarial, y ni el motivo ni la dirección del portal viajan en el DTO.
    /// </summary>
    [Fact]
    public async Task El_rol_Cliente_ve_el_estado_de_sus_Centros_sin_motivo_ni_direccion_y_nada_de_otros_Clientes_empresariales()
    {
        var e = new Escenario();
        var suyo = e.ConEmpresa("Su Cliente empresarial");
        var otro = e.ConEmpresa("Otro Cliente empresarial");
        var centroSuyo = e.ConCentro(suyo, "Centro suyo");
        var centroAjeno = e.ConCentro(otro, "Centro ajeno");
        var nalanda = e.ConPlataforma("Nalanda");
        var enSuyo = e.Acreditar(centroSuyo, nalanda, "https://nalanda.example/acceso");
        e.Rechazar(enSuyo, "Motivo interno");
        e.Acreditar(centroAjeno, nalanda, "https://nalanda.example/otro");

        var usuarioDeCliente = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [e.Contratista.Id],
            centroIdsVisibles: [centroSuyo.Id], centroIdsParaGestion: []);
        var resultado = await e.LeerAsync(usuarioDeCliente);

        resultado!.Acreditaciones.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Id = enSuyo.Id,
            Estado = EstadoAcreditacion.Rechazada,
            CentroNombre = "Centro suyo",
            UltimoMotivoRechazo = (string?)null,
            UrlAccesoCanal = (string?)null
        });
    }

    /// <summary>
    /// Decisión de Chris del 2026-11-14: el motivo del historial de rechazos, también el de un rechazo anotado a mano, solo lo
    /// reciben los roles que leen el historial de reclamaciones. Consulta y el Usuario de Cliente reciben el resto de la
    /// acreditación (estado, contexto y, con el mismo alcance de gestión, la dirección del portal), no el motivo. Aquí el
    /// alcance es total para todos: lo que corta es el rol, no la cartera.
    /// </summary>
    [Theory]
    [InlineData("Administrador", true)]
    [InlineData("DireccionCae", true)]
    [InlineData("CoordinadorCae", true)]
    [InlineData("GestorCae", true)]
    [InlineData("Consulta", false)]
    [InlineData("Cliente", false)]
    [InlineData(null, false)]
    public async Task El_motivo_del_historial_de_rechazos_solo_llega_a_quien_lee_reclamaciones(string? rol, bool recibeMotivo)
    {
        var e = new Escenario();
        var centro = e.ConCentro(e.ConEmpresa("Cliente empresarial"), "Centro Norte");
        var aMano = e.Acreditar(centro, e.ConPlataforma("Nalanda"), "https://nalanda.example/acceso");
        e.RechazarAMano(aMano, "Falta la firma del técnico");
        var porMenu = e.Acreditar(e.ConCentro(e.ConEmpresa("Otro Cliente empresarial"), "Nave Sur"), e.ConPlataforma("CTAIMA"),
            "https://ctaima.example/acceso");
        e.Rechazar(porMenu, "Documento ilegible");

        var resultado = await e.LeerAsync(rol: rol);

        resultado!.Acreditaciones.Select(a => (a.Id, a.Estado, a.UrlAccesoCanal, a.UltimoMotivoRechazo)).Should().BeEquivalentTo(
            [
                (aMano.Id, EstadoAcreditacion.Rechazada, "https://nalanda.example/acceso", recibeMotivo ? "Falta la firma del técnico" : null),
                (porMenu.Id, EstadoAcreditacion.Rechazada, "https://ctaima.example/acceso", recibeMotivo ? "Documento ilegible" : (string?)null)
            ]);
    }

    [Fact]
    public async Task El_motivo_y_la_direccion_solo_llegan_del_Centro_que_se_gestiona()
    {
        var e = new Escenario();
        var cliente = e.ConEmpresa("Cliente empresarial");
        var centroA = e.ConCentro(cliente, "Centro A");
        var centroB = e.ConCentro(cliente, "Centro B");
        var nalanda = e.ConPlataforma("Nalanda");
        var enA = e.Acreditar(centroA, nalanda, "https://a.example");
        e.Rechazar(enA, "Motivo en A");
        var enB = e.Acreditar(centroB, nalanda, "https://b.example");
        e.Rechazar(enB, "Motivo en B");

        var gestorDeA = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [e.Contratista.Id],
            centroIdsVisibles: [centroA.Id, centroB.Id], centroIdsParaGestion: [centroA.Id]);
        var resultado = await e.LeerAsync(gestorDeA);

        resultado!.Acreditaciones.Select(a => (a.CentroNombre, a.UltimoMotivoRechazo, a.UrlAccesoCanal)).Should().Equal(
            [("Centro A", "Motivo en A", "https://a.example"), ("Centro B", (string?)null, (string?)null)]);
    }

    [Fact]
    public async Task Un_Gestor_CAE_fuera_de_cartera_no_recibe_nada_del_Documento()
    {
        var e = new Escenario();
        var centro = e.ConCentro(e.ConEmpresa("Cliente empresarial"), "Centro");
        var acreditacion = e.Acreditar(centro, e.ConPlataforma("Nalanda"), "https://nalanda.example");
        e.Rechazar(acreditacion, "Motivo");

        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [],
            centroIdsVisibles: [centro.Id], centroIdsParaGestion: [centro.Id]);

        (await e.LeerAsync(fueraDeCartera)).Should().BeNull("un Documento que no lee responde igual que uno que no existe");
        (await e.LeerAsync()).Should().NotBeNull("control positivo: con alcance sí lo recibe");
    }

    [Fact]
    public async Task Las_acreditaciones_de_Centros_que_no_ve_no_aparecen_aunque_el_Documento_si_sea_legible()
    {
        var e = new Escenario();
        var cliente = e.ConEmpresa("Cliente empresarial");
        var visible = e.ConCentro(cliente, "Visible");
        var oculto = e.ConCentro(cliente, "Oculto");
        var nalanda = e.ConPlataforma("Nalanda");
        e.Acreditar(oculto, nalanda);

        var gestor = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [e.Contratista.Id],
            centroIdsVisibles: [visible.Id]);
        var resultado = await e.LeerAsync(gestor);

        resultado.Should().NotBeNull();
        resultado!.Acreditaciones.Should().BeEmpty();
    }

    /// <summary>P1-X2, como el listado agrupado: un Centro sin gestión CAE no genera trabajo de acreditación, así que no sale.</summary>
    [Fact]
    public async Task Las_acreditaciones_de_un_Centro_sin_gestion_CAE_no_aparecen()
    {
        var e = new Escenario();
        var cliente = e.ConEmpresa("Cliente empresarial");
        var conGestion = e.ConCentro(cliente, "Con gestión");
        var sinGestion = e.ConCentro(cliente, "Sin gestión");
        sinGestion.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);
        var nalanda = e.ConPlataforma("Nalanda");
        var enConGestion = e.Acreditar(conGestion, nalanda);
        e.Acreditar(sinGestion, nalanda);

        var resultado = await e.LeerAsync();

        resultado!.Acreditaciones.Should().ContainSingle().Which.Id.Should().Be(enConGestion.Id);
    }

    [Fact]
    public async Task Una_direccion_con_credenciales_incrustadas_no_sale_ni_para_quien_gestiona()
    {
        var e = new Escenario();
        var centro = e.ConCentro(e.ConEmpresa("Cliente empresarial"), "Centro Norte");
        e.Acreditar(centro, e.ConPlataforma("Nalanda"), "https://usuario-ficticio:clave-ficticia@nalanda.example/acceso");

        var resultado = await e.LeerAsync();

        resultado!.Acreditaciones.Should().ContainSingle()
            .Which.Should().Match<AcreditacionDelDocumentoDto>(a => a.UrlAccesoCanal == null && a.UrlAccesoOculta);
    }

    [Fact]
    public async Task Sin_la_Plataforma_CAE_ni_el_Cliente_empresarial_en_su_contexto_la_fila_sale_con_el_nombre_de_reserva()
    {
        var e = new Escenario();
        var clienteAusente = new Empresa("Cliente empresarial que no se lee"); // no está en el contexto de Empresas
        var centro = e.ConCentro(clienteAusente, "Centro");
        var plataformaAusente = new ProveedorPlataformaCae("fantasma", "Fantasma"); // no está en el contexto de Plataformas CAE
        var acreditacion = e.Acreditar(centro, plataformaAusente);

        var resultado = await e.LeerAsync();

        resultado!.Acreditaciones.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Id = acreditacion.Id,
            ProveedorId = plataformaAusente.Id,
            PlataformaNombre = "—",
            PlataformaCodigo = (string?)null,
            ClienteEmpresarialNombre = "—",
            CentroNombre = "Centro"
        });
    }
}
