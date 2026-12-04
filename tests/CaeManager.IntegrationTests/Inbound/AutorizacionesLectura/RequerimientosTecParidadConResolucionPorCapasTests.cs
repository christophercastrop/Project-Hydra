using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Paridad de la regla de capas entre la base y el dominio (decisión X-2, opción A): la regla vive dos veces, en plpgsql
/// (<c>app_inbound_tec_requerimientos()</c>, migración <c>AlineaLecturaRequerimientosTecConCapas</c>) y en C#
/// (<see cref="ResolucionRequisitosPorCapas"/>, la que usa la aptitud del Tenant TCE a través de <c>ValoradorRequisitoInbound</c>),
/// y esta prueba vigila que no se separen. Sobre una sola siembra, lo que la función devuelve leída con <c>cae_app_runtime</c> y el
/// contexto firmado del Tenant TEC se compara con lo que resuelve el dominio sobre los mismos datos, cargados con el contexto del
/// Tenant TCE: por cada contrato de acceso y nivel, la entidad, el tipo de documento, la capa, las vigencias, la tolerancia y el
/// bloqueo; y, por cada Trabajador del Tenant TEC, los niveles que un «No aplica» le quita.
/// <para>
/// Las capas que alcanzan a cada contrato se seleccionan aquí con el mismo criterio que <c>ValoradorRequisitoInbound</c>
/// (privado en Application): la plantilla del Centro, las exigencias de su Cliente empresarial, las de sus Actividades y las de sus
/// riesgos Validados. La resolución, que es lo que se vigila, es la de Domain sin copiar nada.
/// </para>
/// <para>
/// Fuera de la comparación, por diseño del primer corte de la función: el ajuste «Incluir» (la función no lo devuelve; divergencia
/// conocida, ver <see cref="Divergencia_conocida_un_Incluir_lo_exige_la_resolucion_y_la_funcion_aun_no_lo_devuelve"/>) y los tipos que cubren cada nivel por una
/// equivalencia (la función no tiene columna para ellos). El modelo de contratación del Trabajador tampoco: la función devuelve la
/// máscara y la resolución se llama sin modelo, como la aptitud, de modo que las dos piden todo.
/// </para>
/// </summary>
public class RequerimientosTecParidadConResolucionPorCapasTests : IAsyncLifetime
{
    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private static readonly AtributosRequisito N1Fija = Basicos with
    {
        Origen = OrigenRequisito.LegalN1,
        ModoVigencia = ModoVigenciaRequisito.Fija,
        VigenciaMeses = 12,
    };

    /// <summary>Los requisitos de cada escenario, por la clave con la que se siembran.</summary>
    private static readonly Dictionary<string, string[]> Escenarios = new()
    {
        ["capas"] = ["centro n3", "centro n2", "cliente", "cliente ajeno", "compartido centro", "compartido cliente", "actividad",
            "otra actividad", "riesgo validado", "riesgo propuesto"],
        ["pais"] = ["nacional", "extranjero", "empresa todos"],
        ["ajustes"] = ["centro n1", "n1 relaja", "n1 incomparable", "modificado", "modificado bloquea", "modificado futuro"],
        ["no aplica"] = ["no aplica bloquea", "no aplica no bloquea", "no aplica sujeto", "no aplica futuro"],
        ["equivalencias"] = ["equivalencia activa", "equivalencia retirada"],
    };

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _otroTec = new("Otro Tenant TEC de prueba");
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly Dictionary<string, Guid> _requisitos = [];
    private readonly Dictionary<string, Guid> _tipos = [];

    private Guid _espana;
    private Guid _francia;
    private Guid _delOtroTec;
    private Guid _pilar;
    private Guid _jorge;
    private Guid _trabajadorOtroTec;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tec, _otroTec);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tec.Id))
        {
            var propia = new Empresa("Montajes Moncayo S.L.", "B10380194");
            contexto.Empresas.Add(propia);
            await contexto.SaveChangesAsync();
            var pilar = Trabajador.DeEmpresa(propia.Id, "Pilar", "Sanz Gil", "11111111H");
            var jorge = Trabajador.DeEmpresa(propia.Id, "Jorge", "Lacasa Pérez", "12345678Z");
            contexto.Trabajadores.AddRange(pilar, jorge);
            await contexto.SaveChangesAsync();
            (_pilar, _jorge) = (pilar.Id, jorge.Id);
        }

        await using (var contexto = Contexto(_otroTec.Id))
        {
            var propia = new Empresa("Otra contratista", "B10380210");
            contexto.Empresas.Add(propia);
            await contexto.SaveChangesAsync();
            var ajeno = Trabajador.DeEmpresa(propia.Id, "Luis", "Gómez Ara", "77189989B");
            contexto.Trabajadores.Add(ajeno);
            await contexto.SaveChangesAsync();
            _trabajadorOtroTec = ajeno.Id;
        }

        await SembrarTceAsync();
    }

    private async Task SembrarTceAsync()
    {
        await using var contexto = Contexto(_tce.Id);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial de Delta Sur", "B10380186", false, null, null);
        var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380202", false, null, null);
        var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
        var otraContratista = new Empresa("Otra contratista", "B10380228");
        contexto.Empresas.AddRange(cliente, otroCliente, contratista, otraContratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Nave logística de Delta Sur");
        contexto.Centros.Add(centro);
        var soldadura = new ActividadCatalogo("x2p-soldadura", "Soldadura");
        var pintura = new ActividadCatalogo("x2p-pintura", "Pintura");
        var altura = RiesgoCatalogo.Nuevo("x2p-caida-altura", "Caída en altura");
        var electrico = RiesgoCatalogo.Nuevo("x2p-electrico", "Riesgo eléctrico");
        contexto.CatalogoActividades.AddRange(soldadura, pintura);
        contexto.CatalogoRiesgos.AddRange(altura, electrico);

        var tipos = new Dictionary<string, TipoDocumento>();
        // R-6 niega la tolerancia a un tipo que revela salud, y el constructor deja por defecto la categoría especial de salud:
        // los tipos que llevan tolerancia se crean con datos personales sin salud y con grupo.
        string[] conTolerancia = ["modificado", "centro n1"];
        void Tipo(string clave, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador)
        {
            var tipo = conTolerancia.Contains(clave)
                ? new TipoDocumento($"Tipo {clave}", null, false, tipos.Count, ambito, sensibilidad: SensibilidadDocumental.DatosPersonales)
                : new TipoDocumento($"Tipo {clave}", null, false, tipos.Count, ambito);
            tipos[clave] = tipo;
            contexto.TiposDocumento.Add(tipo);
        }

        foreach (var clave in new[] { "centro n3", "centro n2", "centro n1", "cliente", "cliente ajeno", "compartido", "actividad",
                     "otra actividad", "riesgo validado", "riesgo propuesto", "n1 relaja", "n1 incomparable", "modificado",
                     "modificado bloquea", "modificado futuro", "no aplica bloquea", "no aplica no bloquea", "no aplica sujeto",
                     "no aplica futuro", "equivalencia activa", "equivalencia retirada", "equivalente activo", "equivalente retirado",
                     "incluido" })
            Tipo(clave);
        foreach (var clave in new[] { "nacional", "extranjero", "empresa todos", "respaldo" })
            Tipo(clave, AmbitoAplicacion.Empresa);
        var baseN2 = new RequisitoBase("x2p-n2", "Base N2 de convenio", "Convenio colectivo del sector", NivelExigencia.N2);
        var basesN1 = new[] { "centro n1", "n1 relaja", "n1 incomparable" }
            .ToDictionary(c => c, c => new RequisitoBase($"x2p-{c.Replace(' ', '-')}", $"Base {c}", "Ley 31/1995", NivelExigencia.N1));
        contexto.CatalogoRequisitosBase.Add(baseN2);
        contexto.CatalogoRequisitosBase.AddRange(basesN1.Values);
        foreach (var clave in conTolerancia)
            tipos[clave].EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        await contexto.SaveChangesAsync();
        foreach (var (clave, tipo) in tipos)
            _tipos[clave] = tipo.Id;

        void Pedir(PlantillaRequisitos plantilla, string clave, AtributosRequisito atributos, RequisitoBase? requisitoBase = null,
            string? tipo = null) =>
            _requisitos[clave] = plantilla.AnadirRequisito(tipos[tipo ?? clave], requisitoBase, atributos).Id;

        // Capa del Centro: N1, N2 y N3, y casi todos los escenarios de ajustes, «No aplica» y equivalencias.
        var deCentro = PlantillaRequisitos.ParaCentro(centro.Id);
        Pedir(deCentro, "centro n3", Basicos);
        Pedir(deCentro, "centro n2", Basicos with
        {
            Origen = OrigenRequisito.Convenio,
            ModoVigencia = ModoVigenciaRequisito.Fija,
            VigenciaMeses = 24,
        }, baseN2);
        Pedir(deCentro, "centro n1", N1Fija with { ToleranciaDias = 15 }, basesN1["centro n1"]);
        Pedir(deCentro, "n1 relaja", N1Fija with { VigenciaMeses = 6 }, basesN1["n1 relaja"]);
        Pedir(deCentro, "n1 incomparable", N1Fija, basesN1["n1 incomparable"]);
        Pedir(deCentro, "modificado", Basicos with { ToleranciaDias = 10 });
        Pedir(deCentro, "modificado bloquea", Basicos with { BloqueaAcceso = false });
        Pedir(deCentro, "modificado futuro", Basicos);
        Pedir(deCentro, "no aplica bloquea", Basicos);
        Pedir(deCentro, "no aplica no bloquea", Basicos with { BloqueaAcceso = false });
        Pedir(deCentro, "no aplica sujeto", Basicos);
        Pedir(deCentro, "no aplica futuro", Basicos);
        Pedir(deCentro, "equivalencia activa", Basicos);
        Pedir(deCentro, "equivalencia retirada", Basicos);
        Pedir(deCentro, "compartido centro", Basicos, tipo: "compartido");
        Pedir(deCentro, "nacional", Basicos with { SePideA = DestinatarioRequisito.Nacionales });
        Pedir(deCentro, "extranjero", Basicos with { SePideA = DestinatarioRequisito.Extranjeros });
        Pedir(deCentro, "empresa todos", Basicos);

        // Exigencias del Cliente empresarial del contrato (con el mismo tipo que el Centro, «Cubre 2 niveles») y de otro.
        var exigencia = Basicos with { Origen = OrigenRequisito.ExigenciaN3 };
        var deCliente = PlantillaRequisitos.ParaExigenciasDe(cliente.Id);
        Pedir(deCliente, "cliente", exigencia with { ModoVigencia = ModoVigenciaRequisito.SinVencimiento });
        Pedir(deCliente, "compartido cliente", exigencia with { ModoVigencia = ModoVigenciaRequisito.Fija, VigenciaMeses = 12 },
            tipo: "compartido");
        var deOtroCliente = PlantillaRequisitos.ParaExigenciasDe(otroCliente.Id);
        Pedir(deOtroCliente, "cliente ajeno", exigencia);

        var deSoldadura = PlantillaRequisitos.ParaActividad(soldadura);
        Pedir(deSoldadura, "actividad", Basicos);
        var dePintura = PlantillaRequisitos.ParaActividad(pintura);
        Pedir(dePintura, "otra actividad", Basicos);
        var deAltura = PlantillaRequisitos.ParaRiesgo(altura);
        Pedir(deAltura, "riesgo validado", Basicos);
        var deElectrico = PlantillaRequisitos.ParaRiesgo(electrico);
        Pedir(deElectrico, "riesgo propuesto", Basicos);
        contexto.PlantillasRequisitos.AddRange(deCentro, deCliente, deOtroCliente, deSoldadura, dePintura, deAltura, deElectrico);

        ContratoAcceso Contrato(Guid empresaContratista, string? pais, Guid tenantContratista)
        {
            var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, empresaContratista, _hoy.AddDays(-10), null, null);
            contrato.FijarPaisEmpresaContratista(pais);
            contrato.VincularTenantContratista(tenantContratista);
            contexto.ContratosAcceso.Add(contrato);
            return contrato;
        }

        var espana = Contrato(contratista.Id, "ES", _tec.Id);
        var francia = Contrato(contratista.Id, "FR", _tec.Id);
        // Mismo Centro, Cliente empresarial y Actividad que el de España, pero del otro Tenant TEC: no debe salir al primero.
        var delOtroTec = Contrato(otraContratista.Id, "ES", _otroTec.Id);
        contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorDeltaSur",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
        var respaldo = Documento.DeEmpresa(cliente.Id, tipos["respaldo"].Id, _hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
        contexto.Documentos.Add(respaldo);
        await contexto.SaveChangesAsync();

        // Capas por contrato: la Soldadura y el riesgo de altura (Validado) son del de España y del otro Tenant TEC; el riesgo
        // eléctrico solo está propuesto; la Pintura es del de Francia.
        var alturaEspana = RiesgoContrato.Proponer(espana.Id, altura, _usuarioTce);
        alturaEspana.Validar(_usuarioTce, DateTime.UtcNow);
        var alturaOtroTec = RiesgoContrato.Proponer(delOtroTec.Id, altura, _usuarioTce);
        alturaOtroTec.Validar(_usuarioTce, DateTime.UtcNow);
        contexto.ActividadesContrato.AddRange(
            ActividadContrato.Anadir(espana.Id, soldadura, _usuarioTce),
            ActividadContrato.Anadir(francia.Id, pintura, _usuarioTce),
            ActividadContrato.Anadir(delOtroTec.Id, soldadura, _usuarioTce));
        contexto.RiesgosContrato.AddRange(alturaEspana, alturaOtroTec, RiesgoContrato.Proponer(espana.Id, electrico, _usuarioTce));

        var requisitos = await contexto.RequisitosPlantilla.ToDictionaryAsync(r => r.Id);
        RequisitoPlantilla Requisito(string clave) => requisitos[_requisitos[clave]];

        // «No aplica», todos del contrato de España: uno que quita un nivel que bloquea, otro que quita uno que no bloquea, uno de
        // un Trabajador (del Tenant TEC, de otro Tenant TEC y desconocido) y uno que aún no ha empezado (dos días de margen: el día
        // de la función sale de now()).
        ExcepcionRequisito NoAplica(string clave, Guid? sujeto, DateOnly desde) => ExcepcionRequisito.Marcar(
            espana.Id, Requisito(clave), sujeto, "Visita sin trabajos", "Ana Ruiz", "Directora de PRL", respaldo.Id, _usuarioTce,
            desde, null, _hoy);
        contexto.ExcepcionesRequisito.AddRange(
            NoAplica("no aplica bloquea", null, _hoy.AddDays(-2)),
            NoAplica("no aplica no bloquea", null, _hoy.AddDays(-2)),
            NoAplica("no aplica sujeto", _pilar, _hoy.AddDays(-2)),
            NoAplica("no aplica sujeto", _trabajadorOtroTec, _hoy.AddDays(-2)),
            NoAplica("no aplica sujeto", Guid.NewGuid(), _hoy.AddDays(-2)),
            NoAplica("no aplica futuro", null, _hoy.AddDays(2)));

        // Ajustes del contrato de España: uno que endurece un N1 (vigencia más corta, menos tolerancia y bloqueo), uno que hace
        // bloquear un nivel que no bloqueaba, uno que sustituye los valores de un N3, uno futuro, uno «Incluir» y dos sobre N1 que
        // relajarían o no son comparables.
        AjusteRequisitoContrato Modificar(string clave, ValoresModificadosRequisito valores, int desdeDias = -2) =>
            AjusteRequisitoContrato.Modificar(espana.Id, Requisito(clave), tipos[clave], valores, "Exigencia del contrato", _usuarioTce,
                _hoy.AddDays(desdeDias), null, _hoy);
        var relaja = Modificar("n1 relaja", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 3, null, null));
        var incomparable = Modificar("n1 incomparable", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, null));
        contexto.AjustesRequisitoContrato.AddRange(
            Modificar("centro n1", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 5, true)),
            Modificar("modificado", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 5, false)),
            Modificar("modificado bloquea", new ValoresModificadosRequisito(null, null, null, true)),
            Modificar("modificado futuro", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, false), desdeDias: 2),
            AjusteRequisitoContrato.Incluir(espana.Id, tipos["incluido"], new AtributosInclusionRequisito(
                    ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Todos, false, null,
                    AmbitoDocumentoRequisito.GeneralTec),
                "Exigencia del contrato", _usuarioTce, _hoy.AddDays(-2), null, _hoy),
            relaja, incomparable);

        // Una equivalencia activa y otra retirada.
        var retirada = EquivalenciaDocumental.Crear(tipos["equivalente retirado"], Requisito("equivalencia retirada"));
        retirada.Retirar();
        contexto.EquivalenciasDocumentales.AddRange(
            EquivalenciaDocumental.Crear(tipos["equivalente activo"], Requisito("equivalencia activa")), retirada);
        await contexto.SaveChangesAsync();

        // El dominio rechaza al crear un «Modificar» que relaja un N1; si llega a la base (un requisito que sube a N1 después),
        // las dos reglas deben ignorarlo igual. Se fuerza con la identidad propietaria, que no pasa por el dominio.
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var forzar = new NpgsqlCommand(
            """
            UPDATE "AjustesRequisitoContrato" SET "VigenciaMeses" = 24, "BloqueaAcceso" = false WHERE "Id" = @relaja;
            UPDATE "AjustesRequisitoContrato" SET "ModoVigencia" = 'LaPoneElDocumento', "VigenciaMeses" = NULL WHERE "Id" = @incomparable;
            """, propietario);
        forzar.Parameters.AddWithValue("relaja", relaja.Id);
        forzar.Parameters.AddWithValue("incomparable", incomparable.Id);
        await forzar.ExecuteNonQueryAsync();

        (_espana, _francia, _delOtroTec) = (espana.Id, francia.Id, delOtroTec.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task La_funcion_y_la_resolucion_por_capas_piden_los_mismos_niveles_al_Tenant_TEC()
    {
        var sql = Niveles(await LeerComoRuntimeAsync(_tec.Id, _usuarioTec));
        var dominio = Resolver(await CargarComoTceAsync(_tec.Id), sujetoId: null);

        sql.Should().NotBeEmpty();
        sql.Should().BeEquivalentTo(dominio, "la regla de capas de la base y la del dominio no deben separarse (X-2, opción A)");
    }

    [Theory]
    [InlineData("capas")]
    [InlineData("pais")]
    [InlineData("ajustes")]
    [InlineData("no aplica")]
    [InlineData("equivalencias")]
    public async Task Cada_escenario_coincide_entre_la_funcion_y_la_resolucion_por_capas(string escenario)
    {
        var claves = Escenarios[escenario];
        var sql = Niveles(await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Where(n => claves.Contains(n.Clave)).ToList();
        var dominio = Resolver(await CargarComoTceAsync(_tec.Id), sujetoId: null).Where(n => claves.Contains(n.Clave)).ToList();

        dominio.Should().NotBeEmpty("cada escenario siembra al menos un nivel que se pide");
        sql.Should().BeEquivalentTo(dominio, $"escenario «{escenario}»");
    }

    [Fact]
    public async Task Un_No_aplica_de_un_Trabajador_quita_en_la_funcion_lo_mismo_que_en_la_resolucion()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        var datos = await CargarComoTceAsync(_tec.Id);
        var paraTodos = Quitados(datos, sujetoId: null);

        foreach (var trabajador in new[] { _pilar, _jorge })
        {
            var sql = filas.Where(f => f.NoAplicaSujetoIds.Contains(trabajador))
                .Select(f => (f.ContratoAccesoId, Clave(f.RequisitoId))).ToList();
            var dominio = Quitados(datos, trabajador).Except(paraTodos).ToList();
            sql.Should().BeEquivalentTo(dominio, "el «No aplica» de un Trabajador concreto se lee igual en la base y en el dominio");

            // Lo que el dominio sigue pidiendo a ese Trabajador es lo que la función pide sin los niveles que lo listan.
            var pedidosSql = Niveles(filas.Where(f => f.Entidad == nameof(EntidadRequisito.Trabajador)
                                                      && !f.NoAplicaSujetoIds.Contains(trabajador)).ToList());
            var pedidosDominio = Resolver(datos, trabajador).Where(n => n.Entidad == nameof(EntidadRequisito.Trabajador)).ToList();
            pedidosSql.Should().BeEquivalentTo(pedidosDominio);
        }

        Quitados(datos, _pilar).Except(paraTodos).Should().Equal([(_espana, "no aplica sujeto")], "la siembra tiene efecto");
        Quitados(datos, _jorge).Except(paraTodos).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_No_aplica_quita_el_nivel_en_las_dos_reglas_bloquee_o_no()
    {
        var sql = Niveles(await LeerComoRuntimeAsync(_tec.Id, _usuarioTec));
        var datos = await CargarComoTceAsync(_tec.Id);
        var espana = datos.Contratos.Single(c => c.Id == _espana);

        sql.Should().NotContain(n => n.Contrato == _espana && (n.Clave == "no aplica bloquea" || n.Clave == "no aplica no bloquea"));
        sql.Should().Contain(n => n.Contrato == _francia && n.Clave == "no aplica bloquea")
            .And.Contain(n => n.Contrato == _francia && n.Clave == "no aplica no bloquea", "el «No aplica» es del contrato de España");

        var efectivos = ResolverContrato(datos, espana, EntidadRequisito.Trabajador, sujetoId: null);
        var bloquea = efectivos.Single(e => e.TipoDocumentoId == _tipos["no aplica bloquea"]);
        var noBloquea = efectivos.Single(e => e.TipoDocumentoId == _tipos["no aplica no bloquea"]);
        bloquea.Niveles.Should().BeEmpty();
        bloquea.NoAplicaQuitaUnBloqueo.Should().BeTrue();
        noBloquea.Niveles.Should().BeEmpty();
        noBloquea.NoAplicaQuitaUnBloqueo.Should().BeFalse();
    }

    [Fact]
    public async Task Una_equivalencia_no_cambia_lo_que_se_pide_y_solo_la_activa_cubre_en_el_dominio()
    {
        var sql = Niveles(await LeerComoRuntimeAsync(_tec.Id, _usuarioTec));
        var datos = await CargarComoTceAsync(_tec.Id);
        var espana = datos.Contratos.Single(c => c.Id == _espana);

        sql.Where(n => n.Contrato == _espana && n.Clave.StartsWith("equivalencia", StringComparison.Ordinal))
            .Select(n => n.TipoDocumentoId)
            .Should().BeEquivalentTo(new[] { _tipos["equivalencia activa"], _tipos["equivalencia retirada"] },
                "la función pide el tipo propio del requisito, con o sin equivalencia");
        var efectivos = ResolverContrato(datos, espana, EntidadRequisito.Trabajador, sujetoId: null);
        efectivos.Single(e => e.TipoDocumentoId == _tipos["equivalencia activa"]).Niveles.Single().TiposQueLoCubren
            .Should().BeEquivalentTo(new[] { _tipos["equivalencia activa"], _tipos["equivalente activo"] });
        efectivos.Single(e => e.TipoDocumentoId == _tipos["equivalencia retirada"]).Niveles.Single().TiposQueLoCubren
            .Should().BeEquivalentTo(new[] { _tipos["equivalencia retirada"] }, "una equivalencia retirada no cubre");
    }

    [Fact]
    public async Task El_contrato_de_otro_Tenant_TEC_no_sale_y_su_lectura_tambien_coincide_con_la_resolucion()
    {
        var delTec = Niveles(await LeerComoRuntimeAsync(_tec.Id, _usuarioTec));
        var delOtro = Niveles(await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec));
        var dominioOtro = Resolver(await CargarComoTceAsync(_otroTec.Id), sujetoId: null);

        delTec.Should().NotContain(n => n.Contrato == _delOtroTec);
        dominioOtro.Should().NotBeEmpty().And.OnlyContain(n => n.Contrato == _delOtroTec);
        delOtro.Should().BeEquivalentTo(dominioOtro);
    }

    /// <summary>
    /// Divergencia conocida, fijada en vez de omitida (un <c>Skip</c> nuevo solo cabe por entorno,
    /// <c>SkipsDeTestsCongeladosTests</c>): la resolución añade un nivel N3 por cada «Incluir» vigente del contrato y la aptitud lo
    /// exige; la función no lo devuelve (primer corte de <c>AlineaLecturaRequerimientosTecConCapas</c>: el «Incluir» cambia la
    /// clave de la fila, que es contrato y requisito de plantilla, y queda para el segundo corte). Hoy el Tenant TEC no ve ese
    /// requisito. Cuando el segundo corte lo devuelva, este test se pone en rojo: se invierte la última aserción y el «Incluir»
    /// entra en la comparación de <see cref="Resolver"/>.
    /// </summary>
    [Fact]
    public async Task Divergencia_conocida_un_Incluir_lo_exige_la_resolucion_y_la_funcion_aun_no_lo_devuelve()
    {
        var datos = await CargarComoTceAsync(_tec.Id);
        var espana = datos.Contratos.Single(c => c.Id == _espana);
        ResolverContrato(datos, espana, EntidadRequisito.Trabajador, sujetoId: null)
            .Should().Contain(e => e.TipoDocumentoId == _tipos["incluido"] && e.Niveles.Any(n => n.Requisito == null),
                "la resolución exige el nivel incluido");

        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        filas.Should().NotContain(f => f.TipoDocumentoId == _tipos["incluido"],
            "divergencia conocida X-2: el «Incluir» queda para el segundo corte de la función");
    }

    /// <summary>Un nivel exigido, como lo deja cada regla, en la forma en que se comparan.</summary>
    private sealed record Nivel(
        Guid Contrato, string Clave, string Entidad, Guid TipoDocumentoId, string Capa, string Vigencias, int ToleranciaDias,
        bool BloqueaAcceso);

    private sealed record Leida(
        Guid ContratoAccesoId, Guid RequisitoId, Guid TipoDocumentoId, string Entidad, string ModoVigencia, int? VigenciaMeses,
        int? ToleranciaDias, bool BloqueaAcceso, string CapaPlantilla, string? ModoVigenciaAdicional, int? VigenciaMesesAdicional,
        Guid[] NoAplicaSujetoIds);

    /// <summary>Lo que la resolución lee, cargado con el contexto del Tenant TCE para los contratos en que participa un Tenant TEC.</summary>
    private sealed record DatosTce(
        List<ContratoAcceso> Contratos, Dictionary<Guid, List<RequisitoEnCapa>> CapasPorContrato, List<ExcepcionRequisito> Excepciones,
        List<EquivalenciaDocumental> Equivalencias, List<AjusteRequisitoContrato> Ajustes);

    private static string Vigencias(IEnumerable<VigenciaNivel> vigencias) =>
        string.Join(" | ", vigencias.Select(v => $"{v.Modo}:{v.Meses}").Distinct().Order(StringComparer.Ordinal));

    private string Clave(Guid requisito) => _requisitos.Single(r => r.Value == requisito).Key;

    private List<Nivel> Niveles(List<Leida> filas) =>
    [
        .. filas.Select(f => new Nivel(
            f.ContratoAccesoId, Clave(f.RequisitoId), f.Entidad, f.TipoDocumentoId, f.CapaPlantilla,
            Vigencias(VigenciasLeidas(f)), f.ToleranciaDias ?? 0, f.BloqueaAcceso)),
    ];

    /// <summary>La vigencia del nivel y, en un N1 con un «Modificar» que endurece o no es comparable, la adicional.</summary>
    private static IEnumerable<VigenciaNivel> VigenciasLeidas(Leida fila)
    {
        yield return new VigenciaNivel(Enum.Parse<ModoVigenciaRequisito>(fila.ModoVigencia), fila.VigenciaMeses);
        if (fila.ModoVigenciaAdicional is not null)
            yield return new VigenciaNivel(Enum.Parse<ModoVigenciaRequisito>(fila.ModoVigenciaAdicional), fila.VigenciaMesesAdicional);
    }

    private IReadOnlyList<RequisitoEfectivo> ResolverContrato(DatosTce datos, ContratoAcceso contrato, EntidadRequisito entidad, Guid? sujetoId) =>
        ResolucionRequisitosPorCapas.ResolverConNoAplica(
            datos.CapasPorContrato[contrato.Id], contrato.Id, contrato.PaisEmpresaContratista, datos.Excepciones, datos.Equivalencias,
            datos.Ajustes, entidad, entidad == EntidadRequisito.Empresa ? null : sujetoId, tipoContratacion: null, _hoy);

    /// <summary>
    /// Los niveles que la resolución exige en cada contrato y entidad. Sin modelo de contratación, como la aptitud. Los niveles
    /// de un «Incluir» (sin requisito de plantilla) quedan fuera: la función no los devuelve (divergencia conocida, fijada en
    /// <see cref="Divergencia_conocida_un_Incluir_lo_exige_la_resolucion_y_la_funcion_aun_no_lo_devuelve"/>).
    /// </summary>
    private List<Nivel> Resolver(DatosTce datos, Guid? sujetoId) =>
    [
        .. from contrato in datos.Contratos
           from entidad in Enum.GetValues<EntidadRequisito>()
           from efectivo in ResolverContrato(datos, contrato, entidad, sujetoId)
           from nivel in efectivo.Niveles
           where nivel.Requisito is not null
           select new Nivel(
               contrato.Id, Clave(nivel.Requisito!.Id), efectivo.Entidad.ToString(), efectivo.TipoDocumentoId, nivel.Capa!.Value.ToString(),
               Vigencias(nivel.Vigencias), nivel.ToleranciaDias, nivel.BloqueaAcceso),
    ];

    private List<(Guid Contrato, string Clave)> Quitados(DatosTce datos, Guid? sujetoId) =>
    [
        .. from contrato in datos.Contratos
           from efectivo in ResolverContrato(datos, contrato, EntidadRequisito.Trabajador, sujetoId)
           from quitado in efectivo.NivelesNoAplica
           select (contrato.Id, Clave(quitado.Requisito.Id)),
    ];

    /// <summary>
    /// Los datos de la resolución, leídos con el contexto del Tenant TCE: los contratos Activos y vigentes hoy con una participación
    /// vigente de <paramref name="tenantTec"/>, y las capas que alcanzan a cada uno con el criterio de <c>ValoradorRequisitoInbound</c>.
    /// </summary>
    private async Task<DatosTce> CargarComoTceAsync(Guid tenantTec)
    {
        await using var contexto = Contexto(_tce.Id);
        var contratos = (await contexto.ContratosAcceso.AsNoTracking().Include(c => c.Participaciones)
                .Where(c => c.Estado == EstadoContratoAcceso.Activo).Where(ContratoAcceso.EstaVigenteEn(_hoy))
                .ToListAsync())
            .Where(c => c.Participaciones.Any(p => p.TenantContratistaId == tenantTec && p.VigenteEn(_hoy)))
            .ToList();
        var contratoIds = contratos.Select(c => c.Id).ToList();
        var actividades = (await contexto.ActividadesContrato.AsNoTracking().Where(a => contratoIds.Contains(a.ContratoAccesoId))
                .ToListAsync())
            .ToLookup(a => a.ContratoAccesoId, a => a.ActividadId);
        var riesgos = (await contexto.RiesgosContrato.AsNoTracking().Where(r => contratoIds.Contains(r.ContratoAccesoId) && r.Validado)
                .ToListAsync())
            .ToLookup(r => r.ContratoAccesoId, r => r.RiesgoId);
        var plantillas = await contexto.PlantillasRequisitos.AsNoTracking().Where(p => p.Activa).ToDictionaryAsync(p => p.Id);
        var requisitos = await contexto.RequisitosPlantilla.AsNoTracking().Where(r => r.Activo).ToListAsync();

        bool Alcanza(PlantillaRequisitos p, ContratoAcceso c) => p.Tipo switch
        {
            TipoPlantillaRequisitos.DeCentro => p.CentroId == c.CentroId,
            TipoPlantillaRequisitos.ExigenciasClienteEmpresarial => p.ClienteEmpresarialId == c.ClienteEmpresarialId,
            TipoPlantillaRequisitos.PorActividad => p.ActividadId is { } actividad && actividades[c.Id].Contains(actividad),
            TipoPlantillaRequisitos.PorRiesgo => p.RiesgoId is { } riesgo && riesgos[c.Id].Contains(riesgo),
            _ => false,
        };
        var capas = contratos.ToDictionary(
            c => c.Id,
            c => requisitos
                .Where(r => plantillas.TryGetValue(r.PlantillaId, out var p) && Alcanza(p, c))
                .Select(r => new RequisitoEnCapa(r, plantillas[r.PlantillaId].Tipo))
                .ToList());

        return new DatosTce(
            contratos, capas,
            await contexto.ExcepcionesRequisito.AsNoTracking().Where(e => contratoIds.Contains(e.ContratoAccesoId)).ToListAsync(),
            await contexto.EquivalenciasDocumentales.AsNoTracking().ToListAsync(),
            await contexto.AjustesRequisitoContrato.AsNoTracking().Where(a => contratoIds.Contains(a.ContratoAccesoId)).ToListAsync());
    }

    private async Task<List<Leida>> LeerComoRuntimeAsync(Guid tenant, Guid usuario)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);

        await using var comando = new NpgsqlCommand(
            """
            SELECT "ContratoAccesoId", "RequisitoId", "TipoDocumentoId", "Entidad", "ModoVigencia", "VigenciaMeses", "ToleranciaDias",
                   "BloqueaAcceso", "CapaPlantilla", "ModoVigenciaAdicional", "VigenciaMesesAdicional", "NoAplicaSujetoIds"
              FROM public.app_inbound_tec_requerimientos();
            """, conexion, transaccion);
        var filas = new List<Leida>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
        {
            filas.Add(new Leida(
                lector.GetGuid(0), lector.GetGuid(1), lector.GetGuid(2), lector.GetString(3), lector.GetString(4),
                lector.IsDBNull(5) ? null : lector.GetInt32(5), lector.IsDBNull(6) ? null : lector.GetInt32(6), lector.GetBoolean(7),
                lector.GetString(8), lector.IsDBNull(9) ? null : lector.GetString(9), lector.IsDBNull(10) ? null : lector.GetInt32(10),
                lector.GetFieldValue<Guid[]>(11)));
        }

        return filas;
    }

    private CaeManagerDbContext Contexto(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
