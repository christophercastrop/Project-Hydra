using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ControlAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// «Presentes ahora» (AF-10): presente es quien tiene como última fila de su registro en el Centro una entrada. Cubre la
/// definición en sus casos límite, que cuadra con la bitácora, y la autorización de las dos puertas: el Gestor CAE
/// (<c>LeerInbound</c> y Centro en su Asignación de Cartera) y la portería (<c>ControlarAcceso</c> y Centro asignado).
/// </summary>
public partial class ObtenerPresentesAhoraQueryTests
{
    private static readonly DateOnly Lunes = new(2026, 11, 9);

    private readonly Guid _tenantTec = Guid.NewGuid();
    private readonly Guid _ana = Guid.NewGuid();
    private readonly Guid _luis = Guid.NewGuid();
    private readonly Guid _portero = Guid.NewGuid();
    private readonly Empresa _clienteA = Empresa.CrearComoCliente("Cliente empresarial A", "B10380186", false, null, null);
    private readonly Empresa _clienteB = Empresa.CrearComoCliente("Cliente empresarial B", "B10380210", false, null, null);
    private readonly Empresa _montajes = new("Montajes Moncayo S.L.", "B10380194");
    private readonly Empresa _otra = new("Otra contratista S.L.", "B10380202");
    private readonly Centro _centroA;
    private readonly Centro _centroB;
    private readonly ContratoAcceso _contratoA;
    private readonly ContratoAcceso _contratoAOtra;
    private readonly ContratoAcceso _contratoB;

    private readonly List<RegistroAcceso> _registros = [];
    private readonly ContratosAccesoQueryContextFalso _contratos = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly AsignacionesFalsas _asignaciones = new();

    public ObtenerPresentesAhoraQueryTests()
    {
        _centroA = new Centro(_clienteA.Id, _clienteA.Id, "Nave logística norte");
        _centroB = new Centro(_clienteB.Id, _clienteB.Id, "Planta sur");
        _contratoA = ContratoAcceso.Crear(_clienteA.Id, _centroA.Id, _montajes.Id, Lunes.AddDays(-30), null, null);
        _contratoAOtra = ContratoAcceso.Crear(_clienteA.Id, _centroA.Id, _otra.Id, Lunes.AddDays(-30), null, null);
        _contratoB = ContratoAcceso.Crear(_clienteB.Id, _centroB.Id, _montajes.Id, Lunes.AddDays(-30), null, null);
        _contratos.ListaContratos.AddRange([_contratoA, _contratoAOtra, _contratoB]);
        _centros.ListaCentros.AddRange([_centroA, _centroB]);
        _empresas.ListaEmpresas.AddRange([_clienteA, _clienteB, _montajes, _otra]);
        _asignaciones.Filas.Add(new UsuarioControlAccesoCentro(_portero, _centroA.Id));
    }

    [Fact]
    public async Task Esta_presente_quien_tiene_una_entrada_como_ultima_fila_y_no_quien_ya_salio()
    {
        var entradaAna = Entrada(_contratoA, _ana, A(8));
        var entradaLuis = Entrada(_contratoA, _luis, A(8, 30), "Luis Gil");
        Salida(entradaLuis, A(12));

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Total.Should().Be(1);
        var ana = resultado.Presentes.Should().ContainSingle().Subject;
        (ana.Trabajador, ana.EmpresaContratista, ana.EntradaUtc).Should().Be(("Ana Pérez", "Montajes Moncayo S.L.", entradaAna.OcurridoEnUtc));
        (resultado.CentroId, resultado.Centro).Should().Be((_centroA.Id, "Nave logística norte"));
    }

    [Fact]
    public async Task Quien_sale_y_vuelve_a_entrar_esta_presente_una_sola_vez_con_su_ultima_entrada()
    {
        var primera = Entrada(_contratoA, _ana, A(8));
        Salida(primera, A(12));
        var segunda = Entrada(_contratoA, _ana, A(14));

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Presentes.Should().ContainSingle().Which.EntradaUtc.Should().Be(segunda.OcurridoEnUtc);
    }

    [Fact]
    public async Task Quien_vuelve_a_entrar_sin_haber_marcado_la_salida_cuenta_una_vez_y_con_la_ultima_entrada()
    {
        Entrada(_contratoA, _ana, A(8));
        var ultima = Entrada(_contratoA, _ana, A(9));

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Total.Should().Be(1, "el Trabajador no está dos veces dentro; la bitácora sí marca «Sin salida» la primera");
        resultado.Presentes.Single().EntradaUtc.Should().Be(ultima.OcurridoEnUtc);
    }

    [Fact]
    public async Task Quien_entro_en_una_entrada_antigua_y_cerro_la_nueva_no_esta_presente()
    {
        Entrada(_contratoA, _ana, A(8));
        var nueva = Entrada(_contratoA, _ana, A(9));
        Salida(nueva, A(17));

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Presentes.Should().BeEmpty("la última fila es una salida, aunque la primera entrada siga sin salida propia");
    }

    [Fact]
    public async Task Una_salida_corregida_cierra_la_entrada_aunque_tambien_retroceda_el_reloj_de_registro()
    {
        var entrada = Entrada(_contratoA, _ana, A(10));
        Salida(entrada, A(9));

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Presentes.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_la_misma_hora_de_evento_manda_la_hora_de_registro_y_una_salida_registrada_despues_cierra_la_entrada()
    {
        var entrada = Entrada(_contratoA, _ana, A(9), registradoEnUtc: A(9).AddMinutes(1));
        Salida(entrada, A(9), registradoEnUtc: A(9).AddMinutes(2));

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Presentes.Should().BeEmpty("la salida ocurrió a la misma hora pero se registró después: es la última fila");
    }

    [Fact]
    public async Task Con_la_misma_hora_de_evento_una_entrada_registrada_despues_de_la_salida_deja_al_Trabajador_presente()
    {
        var primera = Entrada(_contratoA, _ana, A(8));
        Salida(primera, A(9), registradoEnUtc: A(9).AddMinutes(1));
        Entrada(_contratoA, _ana, A(9), "Ana Pérez Gil", registradoEnUtc: A(9).AddMinutes(2));

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Presentes.Should().ContainSingle().Which.Trabajador.Should().Be("Ana Pérez Gil");
    }

    [Fact]
    public async Task En_empate_de_evento_y_registro_solo_cuenta_quien_tiene_el_Id_mayor_en_la_entrada()
    {
        var id = typeof(Entity).GetProperty(nameof(Entity.Id))!;
        var ana = Entrada(_contratoA, _ana, A(9));
        Salida(ana, A(9));
        id.SetValue(ana, Guid.CreateVersion7(new DateTimeOffset(A(8))));
        id.SetValue(_registros[^1], Guid.CreateVersion7(new DateTimeOffset(A(10))));
        var luis = Entrada(_contratoA, _luis, A(9), "Luis Gil");
        Salida(luis, A(9));
        id.SetValue(luis, Guid.CreateVersion7(new DateTimeOffset(A(11))));
        id.SetValue(_registros[^1], Guid.CreateVersion7(new DateTimeOffset(A(7))));

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Presentes.Should().ContainSingle().Which.Trabajador.Should().Be("Luis Gil");
        resultado.PorEmpresaContratista.Should().ContainSingle().Which.Presentes.Should().Be(1);
    }

    [Fact]
    public async Task Con_dos_entradas_de_la_misma_hora_de_evento_sale_la_registrada_la_ultima()
    {
        Entrada(_contratoA, _ana, A(9), "Ana Pérez Gil", registradoEnUtc: A(9).AddMinutes(3));
        Entrada(_contratoA, _ana, A(9), "Ana Pérez", registradoEnUtc: A(9).AddMinutes(1));

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Total.Should().Be(1);
        resultado.Presentes.Single().Trabajador.Should().Be("Ana Pérez Gil");
    }

    [Fact]
    public async Task Un_Centro_visible_sin_nadie_dentro_sale_con_su_nombre_y_el_no_visible_sin_nada()
    {
        var visible = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);
        var sinCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []);
        var noVisible = await Gestor(alcance: sinCartera).Handle(new(_centroA.Id), CancellationToken.None);
        var porteria = await Porteria(_portero).Handle(new(_centroA.Id), CancellationToken.None);

        (visible.Centro, visible.Total).Should().Be(("Nave logística norte", 0));
        visible.Presentes.Should().BeEmpty();
        visible.PorEmpresaContratista.Should().BeEmpty();
        (porteria.Centro, porteria.Total).Should().Be(("Nave logística norte", 0));
        noVisible.Should().Be(PresentesAhoraDto.Vacio(_centroA.Id), "sin alcance el resultado no lleva el nombre del Centro");
    }

    [Fact]
    public async Task La_presencia_es_por_Centro_y_una_entrada_de_dias_atras_sigue_presente_mientras_no_haya_salida()
    {
        Entrada(_contratoA, _ana, A(8).AddDays(-3));
        var entradaEnB = Entrada(_contratoB, _ana, A(8));
        Salida(entradaEnB, A(10));

        var enA = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);
        var enB = await Gestor().Handle(new(_centroB.Id), CancellationToken.None);

        enA.Presentes.Should().ContainSingle("la salida del Centro B no cierra la entrada del Centro A");
        enB.Presentes.Should().BeEmpty();
    }

    [Fact]
    public async Task El_mismo_Id_de_Trabajador_en_dos_Tenants_TEC_son_dos_presentes_y_el_Id_no_sale()
    {
        Entrada(_contratoA, _ana, A(8));
        Entrada(_contratoA, _ana, A(9), tenantTec: Guid.NewGuid());

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Total.Should().Be(2);
        typeof(PresenteAhoraDto).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(
            ["Trabajador", "EmpresaContratistaId", "EmpresaContratista", "EntradaUtc", "EntradaParaSalidaManualId"], "ni el Id del Trabajador ni el de su Tenant TEC");
        resultado.Presentes.Should().OnlyContain(p => p.EntradaParaSalidaManualId == null);
    }

    [Fact]
    public async Task El_recuento_por_Empresa_contratista_y_la_lista_salen_ordenados_por_Empresa_y_nombre()
    {
        Entrada(_contratoAOtra, _luis, A(8), "Luis Gil");
        Entrada(_contratoA, _ana, A(9), "Zoe Ruiz");
        Entrada(_contratoA, Guid.NewGuid(), A(10), "Ana Pérez");

        var resultado = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        resultado.PorEmpresaContratista.Select(r => (r.EmpresaContratista, r.Presentes)).Should().Equal(
            ("Montajes Moncayo S.L.", 2), ("Otra contratista S.L.", 1));
        resultado.Presentes.Select(p => p.Trabajador).Should().Equal("Ana Pérez", "Zoe Ruiz", "Luis Gil");
        resultado.Total.Should().Be(resultado.PorEmpresaContratista.Sum(r => r.Presentes));
    }

    [Fact]
    public async Task La_presencia_cuadra_con_la_bitacora_del_mismo_Centro()
    {
        Entrada(_contratoA, _ana, A(8));
        var luis = Entrada(_contratoA, _luis, A(8), "Luis Gil");
        Salida(luis, A(11));
        var otra = Entrada(_contratoAOtra, Guid.NewGuid(), A(9), "Marta Gil");
        Salida(otra, A(10));
        Entrada(_contratoAOtra, Guid.NewGuid(), A(9, 30), "Pedro Sanz");

        var presentes = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);
        var bitacora = await new ObtenerBitacoraIngresosQueryHandler(
                Bitacora(), _contratos, _centros, _empresas, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundQuePermite(), new UsuarioLecturaInboundFalso())
            .Handle(new ObtenerBitacoraIngresosQuery(CentroId: _centroA.Id, TamanoPagina: 500), CancellationToken.None);

        var sinSalida = bitacora.Ingresos.Elementos.Where(i => i.SalidaUtc == null).ToList();
        presentes.Presentes.Select(p => (p.Trabajador, p.EntradaUtc)).Should().BeEquivalentTo(
            sinSalida.Select(i => (i.Trabajador, i.EntradaUtc)), "sin entradas repetidas, los presentes son las entradas «Sin salida»");
        presentes.Total.Should().Be(bitacora.EntradasSinSalida);
    }

    [Fact]
    public async Task Sin_LeerInbound_el_Gestor_recibe_vacio_aunque_tenga_ControlarAcceso()
    {
        Entrada(_contratoA, _ana, A(8));

        var resultado = await Gestor(CapacidadInbound.ControlarAcceso).Handle(new(_centroA.Id), CancellationToken.None);

        resultado.Should().Be(PresentesAhoraDto.Vacio(_centroA.Id));
    }

    [Fact]
    public async Task Un_Gestor_CAE_solo_ve_los_presentes_de_los_Centros_de_su_Asignacion_de_Cartera()
    {
        Entrada(_contratoA, _ana, A(8));
        Entrada(_contratoB, _luis, A(8), "Luis Gil");
        var conCarteraA = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, centroIdsVisibles: [_centroA.Id], empresaIdsVisibles: []);
        var sinCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []);

        var propio = await Gestor(alcance: conCarteraA).Handle(new(_centroA.Id), CancellationToken.None);
        var ajeno = await Gestor(alcance: conCarteraA).Handle(new(_centroB.Id), CancellationToken.None);
        var ninguno = await Gestor(alcance: sinCartera).Handle(new(_centroA.Id), CancellationToken.None);
        var todoElTenant = await Gestor().Handle(new(_centroB.Id), CancellationToken.None);

        propio.Presentes.Single().EmpresaContratista.Should().BeNull();
        var grupo = propio.PorEmpresaContratista.Should().ContainSingle().Which;
        grupo.EmpresaContratistaId.Should().Be(_montajes.Id);
        grupo.EmpresaContratista.Should().BeNull();
        grupo.Presentes.Should().Be(1);

        propio.Presentes.Select(p => p.Trabajador).Should().Equal("Ana Pérez");
        ajeno.Should().Be(PresentesAhoraDto.Vacio(_centroB.Id), "el Centro del Cliente empresarial B no está en su cartera");
        ninguno.Should().Be(PresentesAhoraDto.Vacio(_centroA.Id));
        todoElTenant.Presentes.Select(p => p.Trabajador).Should().Equal("Luis Gil");
    }

    [Fact]
    public async Task La_baja_del_Centro_oculta_los_presentes_a_la_porteria_asignada_y_al_Gestor_CAE()
    {
        Entrada(_contratoA, _ana, A(8));
        _centroA.MarcarComoEliminado(_portero);

        var porteria = await Porteria(_portero).Handle(new(_centroA.Id), CancellationToken.None);
        var gestion = await Gestor().Handle(new(_centroA.Id), CancellationToken.None);

        porteria.Should().Be(PresentesAhoraDto.Vacio(_centroA.Id));
        gestion.Should().Be(PresentesAhoraDto.Vacio(_centroA.Id));
    }

    [Fact]
    public async Task Con_papel_Inbound_basta_el_contrato_visible_para_ver_la_razon_social_Q25()
    {
        Entrada(_contratoA, _ana, A(8));
        var sinEmpresas = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, centroIdsVisibles: [_centroA.Id], empresaIdsVisibles: []);

        var presentes = await Gestor(alcance: sinEmpresas, papel: PapelActivo.Inbound).Handle(new(_centroA.Id), CancellationToken.None);

        presentes.Presentes.Select(p => (p.Trabajador, p.EmpresaContratista)).Should().Equal(("Ana Pérez", "Montajes Moncayo S.L."));
    }

    [Fact]
    public async Task La_porteria_ve_los_presentes_de_su_Centro_asignado_y_nada_de_otro_Centro_del_Tenant()
    {
        Entrada(_contratoA, _ana, A(7));
        var vigente = Entrada(_contratoA, _ana, A(8));
        Entrada(_contratoB, _luis, A(8), "Luis Gil");

        var sinEmpresas = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: []);
        var asignado = await Porteria(_portero, alcance: sinEmpresas).Handle(new(_centroA.Id), CancellationToken.None);
        var noAsignado = await Porteria(_portero).Handle(new(_centroB.Id), CancellationToken.None);

        asignado.Presentes.Select(p => (p.Trabajador, p.EmpresaContratista)).Should().Equal(("Ana Pérez", "Montajes Moncayo S.L."));
        asignado.Presentes.Single().EntradaParaSalidaManualId.Should().Be(vigente.Id);
        noAsignado.Should().Be(PresentesAhoraDto.Vacio(_centroB.Id));
    }

    [Fact]
    public async Task La_porteria_de_otra_persona_o_sin_usuario_o_sin_ControlarAcceso_recibe_vacio()
    {
        Entrada(_contratoA, _ana, A(8));

        var otraPersona = await Porteria(Guid.NewGuid()).Handle(new(_centroA.Id), CancellationToken.None);
        var sinUsuario = await Porteria(null).Handle(new(_centroA.Id), CancellationToken.None);
        var soloLeer = await Porteria(_portero, CapacidadInbound.LeerInbound).Handle(new(_centroA.Id), CancellationToken.None);

        otraPersona.Should().Be(PresentesAhoraDto.Vacio(_centroA.Id), "las asignaciones son del usuario actual, no de otro");
        sinUsuario.Should().Be(PresentesAhoraDto.Vacio(_centroA.Id));
        soloLeer.Should().Be(PresentesAhoraDto.Vacio(_centroA.Id), "LeerInbound no abre la puerta de la portería");
    }

    [Fact]
    public async Task Un_rol_con_escritura_no_se_salta_su_Asignacion_de_Cartera_con_una_fila_de_asignacion_de_porteria_obsoleta()
    {
        Entrada(_contratoA, _ana, A(8));
        var sinCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: []);
        var conCarteraA = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centroA.Id]);

        var fueraDeCartera = await PorteriaConEscritura(_portero, sinCartera).Handle(new(_centroA.Id), CancellationToken.None);
        var sinFilaDeAsignacion = Guid.NewGuid();
        var dentroDeCartera = await PorteriaConEscritura(sinFilaDeAsignacion, conCarteraA).Handle(new(_centroA.Id), CancellationToken.None);
        var soloControlAccesoSinCartera = await Porteria(_portero, alcance: sinCartera).Handle(new(_centroA.Id), CancellationToken.None);

        fueraDeCartera.Should().Be(PresentesAhoraDto.Vacio(_centroA.Id), "la fila (usuario, Centro) es de un rol anterior y la cartera actual no incluye el Centro");
        dentroDeCartera.Presentes.Should().ContainSingle("con el Centro en su Asignación de Cartera basta, sin fila de asignación de portería");
        soloControlAccesoSinCartera.Presentes.Should().ContainSingle("el rol de control de acceso lo acota la tabla de asignación, no la cartera");
    }

    private ObtenerPresentesAhoraDelCentroQueryHandler Gestor(
        CapacidadInbound capacidad = CapacidadInbound.LeerInbound, AlcanceDatosServiceFalso? alcance = null,
        PapelActivo papel = PapelActivo.TenantDeOrigen) =>
        new(Bitacora(), _centros, _empresas, alcance ?? new AlcanceDatosServiceFalso(), new Puerta(capacidad), new UsuarioLecturaInboundFalso(papel));

    private ObtenerPresentesAhoraEnPorteriaQueryHandler Porteria(
        Guid? usuario, CapacidadInbound capacidad = CapacidadInbound.ControlarAcceso, AlcanceDatosServiceFalso? alcance = null) =>
        new(Bitacora(), _centros, _empresas, _asignaciones, alcance ?? new AlcanceDatosServiceFalso(), new UsuarioActual(usuario), new Puerta(capacidad));

    /// <summary>Una persona con ControlarAcceso y además ValidarInbound: un rol con escritura, como el Gestor CAE.</summary>
    private ObtenerPresentesAhoraEnPorteriaQueryHandler PorteriaConEscritura(Guid usuario, AlcanceDatosServiceFalso alcance) =>
        new(Bitacora(), _centros, _empresas, _asignaciones, alcance, new UsuarioActual(usuario),
            new Puerta(CapacidadInbound.ControlarAcceso, CapacidadInbound.ValidarInbound));

    private BitacoraAccesoQueryContextFalso Bitacora() => new(_registros);

    private static DateTime A(int hora, int minuto = 0) => DiaDeNegocio.InicioEnUtc(Lunes).AddHours(hora).AddMinutes(minuto);

    private RegistroAcceso Entrada(
        ContratoAcceso contrato, Guid trabajador, DateTime utc, string nombre = "Ana Pérez", Guid? tenantTec = null, DateTime? registradoEnUtc = null)
    {
        var lugar = new RegistroAcceso.LugarRegistroAcceso(contrato.CentroId, contrato.Id, contrato.EmpresaContratistaId);
        var entrada = RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, lugar,
            new RegistroAcceso.Sujeto(Guid.NewGuid(), tenantTec ?? _tenantTec, trabajador, nombre),
            VeredictoRegistroAcceso.Autorizado, utc, registradoEnUtc ?? utc, Guid.NewGuid(), null, Guid.NewGuid());
        _registros.Add(entrada);
        return entrada;
    }

    private void Salida(RegistroAcceso entrada, DateTime utc, DateTime? registradoEnUtc = null) =>
        _registros.Add(RegistroAcceso.RegistrarSalida(
            entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.Sujeto(entrada.CredencialId, entrada.TenantOrigenId, entrada.TrabajadorOrigenId, entrada.SujetoNombre),
            VeredictoRegistroAcceso.Autorizado, utc, registradoEnUtc ?? utc, Guid.NewGuid(), null, Guid.NewGuid()));

    private sealed class BitacoraAccesoQueryContextFalso(List<RegistroAcceso> lista) : IBitacoraAccesoQueryContext
    {
        public IQueryable<RegistroAcceso> RegistrosAcceso => new TestAsyncQueryable<RegistroAcceso>(lista.AsQueryable());
        public IQueryable<Guid> EntradasConCredencialEmitida(Guid centroId) =>
            RegistrosAcceso.Where(r => r.CentroId == centroId).Select(r => r.Id);
        public IQueryable<DocumentoDeCredencial> DocumentosDeCredencial(IReadOnlyCollection<Guid> credencialIds) => throw new NotSupportedException();
    }

    private sealed class Puerta(params CapacidadInbound[] concedidas) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(concedidas.Contains(capacidad));
    }

    private sealed class AsignacionesFalsas : IUsuarioControlAccesoCentroRepository
    {
        public Task BloquearVigenciaDeCentrosAsync(IReadOnlyCollection<Guid> centroIds) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, (string Nombre, Guid ClienteEmpresarialId)>> CentrosDeBajaAsignadosAsync(
            IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, string>> CentrosDeBajaConEntradasAbiertasAsync(
            IReadOnlyCollection<Guid> centrosAsignados, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> CentroVigenteAsync(Guid centroId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public List<UsuarioControlAccesoCentro> Filas { get; } = [];

        public Task<IReadOnlyList<UsuarioControlAccesoCentro>> ObtenerDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UsuarioControlAccesoCentro>>(Filas.Where(f => f.UsuarioId == usuarioId).ToList());

        public void Agregar(UsuarioControlAccesoCentro asignacion) => Filas.Add(asignacion);

        public void Retirar(UsuarioControlAccesoCentro asignacion) => Filas.Remove(asignacion);

        public Task BloquearDeUsuarioAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class UsuarioActual(Guid? id) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult(id);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("ControlAcceso");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("ControlAcceso");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
