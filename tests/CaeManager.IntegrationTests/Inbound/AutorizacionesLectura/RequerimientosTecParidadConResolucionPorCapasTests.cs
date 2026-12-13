using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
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
/// Paridad de la regla de capas entre la base y el dominio (decisión X-2, opción A; segundo corte del 2026-12-04): la regla vive
/// dos veces, en plpgsql (<c>app_inbound_tec_requerimientos()</c>, migración
/// <c>LecturaRequerimientosTecConInclusionesYEquivalencias</c>) y en C# (<see cref="ResolucionRequisitosPorCapas"/>, la que usa
/// la aptitud del Tenant TCE a través de <c>ValoradorRequisitoInbound</c>), y esta prueba vigila que no se separen. Sobre una
/// sola siembra, lo que la función devuelve leída con <c>cae_app_runtime</c> y el contexto firmado del Tenant TEC se compara con
/// lo que resuelve el dominio sobre los mismos datos, cargados con el contexto del Tenant TCE: por cada contrato de acceso y
/// nivel (de plantilla o de un «Incluir»), la entidad, el tipo de documento, la capa, las vigencias, la tolerancia, el bloqueo y
/// los nombres de los tipos equivalentes; y, por cada Trabajador del Tenant TEC, los niveles que un «No aplica» le quita.
/// <para>
/// Las capas que alcanzan a cada contrato se seleccionan aquí con el mismo criterio que <c>ValoradorRequisitoInbound</c>
/// (privado en Application): la plantilla activa del Centro, las exigencias de su Cliente empresarial, las de sus Actividades y
/// las de sus riesgos Validados, con los requisitos activos que no son de un vehículo o máquina (el valorador los excluye al
/// cargar; la función no los filtra, y esta siembra no tiene ninguno). La resolución, que es lo que se vigila, es la de Domain
/// sin copiar nada; la selección de capas, en cambio, es una copia: si el criterio privado del valorador cambia, esta prueba no
/// lo detecta.
/// </para>
/// <para>
/// Lo que el dominio no deja crear (un «Modificar» que relaja un N1, vigencias ya vencidas, borrados lógicos) se fuerza al final
/// de la siembra con la identidad propietaria, para que cada rama de la función que lo descarta tenga una fila que la ejerza. Un
/// «No aplica» sobre un N1 no se siembra: la base lo hace imposible (CHECK <c>CK_ExcepcionesRequisito_NuncaN1</c> sobre la copia
/// del nivel y FK compuesta con el nivel del requisito), así que la rama <c>r."NivelOrigen" = 'N1' OR ...</c> de la función no
/// tiene fila que la ejerza.
/// </para>
/// <para>
/// Un nivel incluido con «Incluir» sale en la función con el id del ajuste en <c>"RequisitoId"</c> y la capa
/// <c>ExigenciaContrato</c>; en el dominio, sin requisito ni capa. Las dos formas se llevan a la misma (<see cref="Resolver"/>).
/// Las equivalencias se comparan como texto, los nombres de los tipos que cubren el nivel además del suyo («Solo texto "también
/// vale"», 2026-12-03): no cambian lo que se pide. Fuera de la comparación, el modelo de contratación del Trabajador: la función
/// devuelve la máscara y la resolución se llama sin modelo, como la aptitud, de modo que las dos piden todo.
/// </para>
/// <para>
/// El dominio puro desconoce el archivo de tipos. Como el valorador, antes de resolver descartamos la equivalencia
/// si se ha archivado el tipo propio o el equivalente. El requisito conserva su tipo propio.
/// B15b-5 (<c>RetirarConFechaAjustesYActividadesContrato</c>). Una Actividad cerrada, una anulada
/// y una que empieza después de hoy no las cuenta ninguna de las dos reglas desde L3 (la aptitud las filtra con
/// <c>ValoradorRequisitoInbound.ActividadCuentaEn</c>, que esta prueba usa para cargar las capas): entran en la comparación y
/// las fija además <see cref="Una_Actividad_que_no_cuenta_hoy_no_la_exigen_ni_la_resolucion_ni_la_funcion"/>, con un contrato
/// que aún no ha empezado. Un «Modificar» anulado que relaja un requisito ya no diverge desde L1
/// (<c>AjusteRequisitoContrato.EstaVigente</c> descarta lo anulado): entra en la comparación y lo fija además
/// <see cref="Un_Modificar_anulado_que_relaja_no_lo_aplican_ni_la_resolucion_ni_la_funcion"/>.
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
            "otra actividad", "riesgo validado", "riesgo propuesto", "plantilla inactiva", "requisito retirado"],
        ["pais"] = ["nacional", "extranjero", "empresa todos", "trabajador nacional", "trabajador extranjero"],
        ["ajustes"] = ["centro n1", "n1 relaja", "n1 incomparable", "n1 sin vencimiento", "modificado", "modificado bloquea",
            "modificado futuro", "modificado sin vencimiento", "modificado vencido", "modificado borrado"],
        ["incluir"] = ["incluido", "incluido fija", "incluido empresa", "incluido futuro", "incluido vencido", "incluido borrado"],
        ["no aplica"] = ["no aplica bloquea", "no aplica no bloquea", "no aplica sujeto", "no aplica futuro", "no aplica vencido",
            "no aplica borrado"],
        ["equivalencias"] = ["equivalencia activa", "equivalencia retirada"],
        ["actividades"] = ["actividad", ActividadCerrada, ActividadAnulada, ActividadFutura],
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
    private Guid _sinPais;
    private Guid _delOtroTec;
    private Guid _sinEmpezar;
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
        var montaje = new ActividadCatalogo("x2p-montaje", "Montaje");
        var demolicion = new ActividadCatalogo("x2p-demolicion", "Demolición");
        var excavacion = new ActividadCatalogo("x2p-excavacion", "Excavación");
        var izado = new ActividadCatalogo("x2p-izado", "Izado de cargas");
        var altura = RiesgoCatalogo.Nuevo("x2p-caida-altura", "Caída en altura");
        var electrico = RiesgoCatalogo.Nuevo("x2p-electrico", "Riesgo eléctrico");
        contexto.CatalogoActividades.AddRange(soldadura, pintura, montaje, demolicion, excavacion, izado);
        contexto.CatalogoRiesgos.AddRange(altura, electrico);

        var tipos = new Dictionary<string, TipoDocumento>();
        // R-6 niega la tolerancia a un tipo que revela salud, y el constructor deja por defecto la categoría especial de salud:
        // los tipos que llevan tolerancia se crean con datos personales sin salud y con grupo.
        // «n1 relaja» lleva la tolerancia que se fuerza en su ajuste.
        string[] conTolerancia = ["modificado", "centro n1", "modificado sin vencimiento", "n1 relaja", "incluido fija"];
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
                     "incluido", "trabajador nacional", "trabajador extranjero", "n1 sin vencimiento", "modificado sin vencimiento",
                     "modificado vencido", "modificado borrado", "no aplica vencido", "no aplica borrado", "plantilla inactiva",
                     "requisito retirado", "equivalente activo 2", "incluido fija", "incluido futuro", "incluido vencido",
                     "incluido borrado", ActividadCerrada, ActividadAnulada, ActividadFutura, ModificarAnulado })
            Tipo(clave);
        foreach (var clave in new[] { "nacional", "extranjero", "empresa todos", "respaldo", "incluido empresa" })
            Tipo(clave, AmbitoAplicacion.Empresa);
        var baseN2 = new RequisitoBase("x2p-n2", "Base N2 de convenio", "Convenio colectivo del sector", NivelExigencia.N2);
        var basesN1 = new[] { "centro n1", "n1 relaja", "n1 incomparable", "n1 sin vencimiento" }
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
        Pedir(deCentro, "n1 sin vencimiento", N1Fija, basesN1["n1 sin vencimiento"]);
        Pedir(deCentro, "modificado", Basicos with { ToleranciaDias = 10 });
        Pedir(deCentro, "modificado bloquea", Basicos with { BloqueaAcceso = false });
        Pedir(deCentro, "modificado futuro", Basicos);
        Pedir(deCentro, "modificado sin vencimiento", Basicos with { ToleranciaDias = 10 });
        Pedir(deCentro, "modificado vencido", Basicos with { BloqueaAcceso = false });
        Pedir(deCentro, "modificado borrado", Basicos with { BloqueaAcceso = false });
        // Bloquea; su «Modificar» lo relaja y se anula al final de la siembra (B15b-5): divergencia conocida.
        Pedir(deCentro, ModificarAnulado, Basicos);
        Pedir(deCentro, "no aplica bloquea", Basicos);
        Pedir(deCentro, "no aplica no bloquea", Basicos with { BloqueaAcceso = false });
        Pedir(deCentro, "no aplica sujeto", Basicos);
        Pedir(deCentro, "no aplica futuro", Basicos);
        Pedir(deCentro, "no aplica vencido", Basicos);
        Pedir(deCentro, "no aplica borrado", Basicos);
        Pedir(deCentro, "equivalencia activa", Basicos);
        Pedir(deCentro, "equivalencia retirada", Basicos);
        Pedir(deCentro, "compartido centro", Basicos, tipo: "compartido");
        // SePideA se lee con el país del contrato en la Empresa contratista y nunca en el Trabajador (#2338).
        Pedir(deCentro, "nacional", Basicos with { SePideA = DestinatarioRequisito.Nacionales });
        Pedir(deCentro, "extranjero", Basicos with { SePideA = DestinatarioRequisito.Extranjeros });
        Pedir(deCentro, "empresa todos", Basicos);
        Pedir(deCentro, "trabajador nacional", Basicos with { SePideA = DestinatarioRequisito.Nacionales });
        Pedir(deCentro, "trabajador extranjero", Basicos with { SePideA = DestinatarioRequisito.Extranjeros });
        // Un requisito retirado no se pide en ninguna de las dos reglas.
        Pedir(deCentro, "requisito retirado", Basicos);
        deCentro.RetirarRequisito(_requisitos["requisito retirado"]);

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
        // Una plantilla retirada de una Actividad del contrato de España: no alcanza.
        var deMontaje = PlantillaRequisitos.ParaActividad(montaje);
        Pedir(deMontaje, "plantilla inactiva", Basicos);
        deMontaje.Retirar();
        // B15b-5: en el contrato de España, la Demolición se cierra al final de la siembra, la Excavación se anula antes de
        // empezar y el Izado empieza dentro de dos días. Ninguna de las tres cuenta hoy en ninguna de las dos reglas.
        var deDemolicion = PlantillaRequisitos.ParaActividad(demolicion);
        Pedir(deDemolicion, ActividadCerrada, Basicos);
        var deExcavacion = PlantillaRequisitos.ParaActividad(excavacion);
        Pedir(deExcavacion, ActividadAnulada, Basicos);
        var deIzado = PlantillaRequisitos.ParaActividad(izado);
        Pedir(deIzado, ActividadFutura, Basicos);
        contexto.PlantillasRequisitos.AddRange(deCentro, deCliente, deOtroCliente, deSoldadura, dePintura, deAltura, deElectrico,
            deMontaje, deDemolicion, deExcavacion, deIzado);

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
        // País desconocido: en la Empresa contratista se pide a nacionales y a extranjeros (falla cerrado).
        var sinPais = Contrato(contratista.Id, null, _tec.Id);
        // Mismo Centro, Cliente empresarial y Actividad que el de España, pero del otro Tenant TEC: no debe salir al primero.
        var delOtroTec = Contrato(otraContratista.Id, "ES", _otroTec.Id);
        // Del Tenant TEC, con la Soldadura, pero empieza dentro de dos días (el día de la función sale de now() en Madrid): ni la
        // función ni la aptitud lo leen hoy, y su Actividad tampoco contaría hoy en él (B15b-5).
        var sinEmpezar = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, _hoy.AddDays(2), null, null);
        sinEmpezar.FijarPaisEmpresaContratista("ES");
        sinEmpezar.VincularTenantContratista(_tec.Id);
        contexto.ContratosAcceso.Add(sinEmpezar);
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
        var actividadCerrada = ActividadContrato.Anadir(espana.Id, demolicion, _usuarioTce);
        // Nace abierta (la base no deja crearla cerrada) y se anula al final de la siembra, antes de empezar.
        var actividadAnulada = ActividadContrato.Anadir(espana, excavacion, _usuarioTce, _hoy.AddDays(3), _hoy);
        contexto.ActividadesContrato.AddRange(
            ActividadContrato.Anadir(espana.Id, soldadura, _usuarioTce),
            ActividadContrato.Anadir(espana.Id, montaje, _usuarioTce),
            ActividadContrato.Anadir(francia.Id, pintura, _usuarioTce),
            ActividadContrato.Anadir(delOtroTec.Id, soldadura, _usuarioTce),
            ActividadContrato.Anadir(sinEmpezar.Id, soldadura, _usuarioTce),
            ActividadContrato.Anadir(espana, izado, _usuarioTce, _hoy.AddDays(2), _hoy),
            actividadCerrada, actividadAnulada);
        contexto.RiesgosContrato.AddRange(alturaEspana, alturaOtroTec, RiesgoContrato.Proponer(espana.Id, electrico, _usuarioTce));

        var requisitos = await contexto.RequisitosPlantilla.ToDictionaryAsync(r => r.Id);
        RequisitoPlantilla Requisito(string clave) => requisitos[_requisitos[clave]];

        // «No aplica», todos del contrato de España: uno que quita un nivel que bloquea, otro que quita uno que no bloquea, uno de
        // un Trabajador (del Tenant TEC, de otro Tenant TEC y desconocido) y uno que aún no ha empezado (dos días de margen: el día
        // de la función sale de now()).
        ExcepcionRequisito NoAplica(string clave, Guid? sujeto, DateOnly desde) => ExcepcionRequisito.Marcar(
            espana.Id, Requisito(clave), sujeto, "Visita sin trabajos", "Ana Ruiz", "Directora de PRL", respaldo.Id, _usuarioTce,
            desde, null, desde);
        contexto.ExcepcionesRequisito.AddRange(
            NoAplica("no aplica bloquea", null, _hoy.AddDays(-2)),
            NoAplica("no aplica no bloquea", null, _hoy.AddDays(-2)),
            NoAplica("no aplica sujeto", _pilar, _hoy.AddDays(-2)),
            NoAplica("no aplica sujeto", _trabajadorOtroTec, _hoy.AddDays(-2)),
            NoAplica("no aplica sujeto", Guid.NewGuid(), _hoy.AddDays(-2)),
            NoAplica("no aplica futuro", null, _hoy.AddDays(2)),
            // Para todos y para Pilar; al final se fuerzan vencidos o borrados, y entonces no quitan nada.
            NoAplica("no aplica vencido", null, _hoy.AddDays(-2)),
            NoAplica("no aplica vencido", _pilar, _hoy.AddDays(-2)),
            NoAplica("no aplica borrado", null, _hoy.AddDays(-2)),
            NoAplica("no aplica borrado", _pilar, _hoy.AddDays(-2)));

        // «Modificar» del contrato de España: uno que endurece un N1 (vigencia más corta, menos tolerancia y bloqueo), uno que hace
        // bloquear un nivel que no bloqueaba, uno que sustituye los valores de un N3, uno futuro y dos sobre N1 que relajarían o
        // no son comparables.
        AjusteRequisitoContrato Modificar(string clave, ValoresModificadosRequisito valores, int desdeDias = -2) =>
            AjusteRequisitoContrato.Modificar(espana.Id, Requisito(clave), tipos[clave], valores, "Exigencia del contrato", _usuarioTce,
                _hoy.AddDays(desdeDias), null, _hoy);
        var relaja = Modificar("n1 relaja", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 3, null, null));
        var incomparable = Modificar("n1 incomparable", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, null));
        var n1SinVencimiento = Modificar("n1 sin vencimiento", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, null));
        var vencido = Modificar("modificado vencido", new ValoresModificadosRequisito(null, null, null, true));
        var borrado = Modificar("modificado borrado", new ValoresModificadosRequisito(null, null, null, true));
        var anulado = Modificar(ModificarAnulado, new ValoresModificadosRequisito(null, null, null, BloqueaAcceso: false));

        // «Incluir», todos del contrato de España: uno que pide el documento con su fecha, uno de vigencia fija con tolerancia,
        // uno a la Empresa contratista (no se filtra por país), uno que aún no ha empezado, y uno vencido y otro borrado que se
        // fuerzan al final. Su nivel sale en la función con el id del ajuste, que se guarda con su clave junto a los requisitos.
        AjusteRequisitoContrato Incluir(string clave, AtributosInclusionRequisito atributos, int desdeDias = -2)
        {
            var inclusion = AjusteRequisitoContrato.Incluir(espana.Id, tipos[clave], atributos, "Exigencia del contrato", _usuarioTce,
                _hoy.AddDays(desdeDias), null, _hoy);
            _requisitos[clave] = inclusion.Id;
            return inclusion;
        }

        var incluidoVencido = Incluir("incluido vencido", new AtributosInclusionRequisito(
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Todos, false, null,
            AmbitoDocumentoRequisito.GeneralTec));
        var incluidoBorrado = Incluir("incluido borrado", new AtributosInclusionRequisito(
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Todos, false, null,
            AmbitoDocumentoRequisito.GeneralTec));
        contexto.AjustesRequisitoContrato.AddRange(
            Incluir("incluido", new AtributosInclusionRequisito(
                ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Todos, false, null,
                AmbitoDocumentoRequisito.GeneralTec)),
            Incluir("incluido fija", new AtributosInclusionRequisito(
                ModoVigenciaRequisito.Fija, 6, 5, false, TiposContratacion.CuentaAjena, true, "Firmado por el Trabajador",
                AmbitoDocumentoRequisito.GeneralTec)),
            Incluir("incluido empresa", new AtributosInclusionRequisito(
                ModoVigenciaRequisito.SinVencimiento, null, null, false, TiposContratacion.Todos, false, null,
                AmbitoDocumentoRequisito.EspecificoTce)),
            Incluir("incluido futuro", new AtributosInclusionRequisito(
                ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Todos, false, null,
                AmbitoDocumentoRequisito.GeneralTec), desdeDias: 2),
            incluidoVencido, incluidoBorrado);
        contexto.AjustesRequisitoContrato.AddRange(
            // Un N3 que pasa a no vencer pierde la tolerancia del requisito.
            Modificar("modificado sin vencimiento", new ValoresModificadosRequisito(ModoVigenciaRequisito.SinVencimiento, null, null, null)),
            n1SinVencimiento, vencido, borrado, anulado,
            Modificar("centro n1", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 5, true)),
            Modificar("modificado", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 5, false)),
            Modificar("modificado bloquea", new ValoresModificadosRequisito(null, null, null, true)),
            Modificar("modificado futuro", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, false), desdeDias: 2),
            relaja, incomparable);

        // Dos equivalencias activas del mismo requisito y una retirada.
        var retirada = EquivalenciaDocumental.Crear(tipos["equivalente retirado"], Requisito("equivalencia retirada"));
        retirada.Retirar();
        contexto.EquivalenciasDocumentales.AddRange(
            EquivalenciaDocumental.Crear(tipos["equivalente activo"], Requisito("equivalencia activa")),
            EquivalenciaDocumental.Crear(tipos["equivalente activo 2"], Requisito("equivalencia activa")), retirada);
        await contexto.SaveChangesAsync();

        // El dominio rechaza al crear un «Modificar» que relaja un N1 (vigencia más larga o que no vence, más tolerancia, sin
        // bloqueo); si llega a la base (un requisito que sube a N1 después), las dos reglas deben ignorarlo igual. Tampoco deja
        // crear un ajuste ni un «No aplica» ya vencidos, ni borra: la base sí los guarda, y las dos reglas deben descartarlos. Se
        // fuerza con la identidad propietaria, que no pasa por el dominio; los borrados no llegan al dominio por el filtro global.
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        // Desde B15b-5 la base tampoco deja cambiar los valores ni las fechas de un ajuste ya empezado (D-1 a): se quita su
        // disparador solo para forzarlos. Con él quitado se anula también un ajuste ya empezado: es el estado al que llega uno
        // que se anuló antes de empezar cuando pasan los días. La Actividad cerrada usa la transición normal, que su disparador
        // sí admite.
        await using var forzar = new NpgsqlCommand(
            """
            ALTER TABLE "AjustesRequisitoContrato" DISABLE TRIGGER "TR_AjustesRequisitoContrato_RetirarConFecha";
            UPDATE "AjustesRequisitoContrato" SET "VigenciaMeses" = 24, "ToleranciaDias" = 30, "BloqueaAcceso" = false WHERE "Id" = @relaja;
            UPDATE "AjustesRequisitoContrato" SET "ModoVigencia" = 'LaPoneElDocumento', "VigenciaMeses" = NULL WHERE "Id" = @incomparable;
            UPDATE "AjustesRequisitoContrato" SET "ModoVigencia" = 'SinVencimiento', "VigenciaMeses" = NULL WHERE "Id" = @n1SinVencimiento;
            UPDATE "AjustesRequisitoContrato" SET "VigenteDesde" = @desdeVencido, "VigenteHasta" = @hastaVencido WHERE "Id" = @vencido;
            UPDATE "AjustesRequisitoContrato" SET "EstaEliminado" = true WHERE "Id" = @borrado;
            UPDATE "AjustesRequisitoContrato" SET "VigenteDesde" = @desdeVencido, "VigenteHasta" = @hastaVencido WHERE "Id" = @incluidoVencido;
            UPDATE "AjustesRequisitoContrato" SET "EstaEliminado" = true WHERE "Id" = @incluidoBorrado;
            UPDATE "AjustesRequisitoContrato"
               SET "AnuladoEnUtc" = now(), "AnuladoPorUsuarioId" = @usuario, "MotivoAnulacion" = 'Ya no hace falta'
             WHERE "Id" = @anulado;
            ALTER TABLE "AjustesRequisitoContrato" ENABLE TRIGGER "TR_AjustesRequisitoContrato_RetirarConFecha";
            UPDATE "ActividadesContrato"
               SET "CerradaEnUtc" = now(), "CerradaPorUsuarioId" = @usuario, "MotivoCierre" = 'Fin de los trabajos',
                   "VigenteHasta" = @hastaVencido
             WHERE "Id" = @actividadCerrada;
            UPDATE "ActividadesContrato"
               SET "CerradaEnUtc" = now(), "CerradaPorUsuarioId" = @usuario, "MotivoCierre" = 'Ya no se hará'
             WHERE "Id" = @actividadAnulada;
            UPDATE "ExcepcionesRequisito" SET "VigenteDesde" = @desdeVencido, "VigenteHasta" = @hastaVencido
             WHERE "ContratoAccesoId" = @espana AND "RequisitoId" = @noAplicaVencido;
            UPDATE "ExcepcionesRequisito" SET "EstaEliminado" = true
             WHERE "ContratoAccesoId" = @espana AND "RequisitoId" = @noAplicaBorrado;
            """, propietario);
        forzar.Parameters.AddWithValue("relaja", relaja.Id);
        forzar.Parameters.AddWithValue("incomparable", incomparable.Id);
        forzar.Parameters.AddWithValue("n1SinVencimiento", n1SinVencimiento.Id);
        forzar.Parameters.AddWithValue("vencido", vencido.Id);
        forzar.Parameters.AddWithValue("borrado", borrado.Id);
        forzar.Parameters.AddWithValue("incluidoVencido", incluidoVencido.Id);
        forzar.Parameters.AddWithValue("incluidoBorrado", incluidoBorrado.Id);
        forzar.Parameters.AddWithValue("anulado", anulado.Id);
        forzar.Parameters.AddWithValue("espana", espana.Id);
        forzar.Parameters.AddWithValue("noAplicaVencido", _requisitos["no aplica vencido"]);
        forzar.Parameters.AddWithValue("noAplicaBorrado", _requisitos["no aplica borrado"]);
        forzar.Parameters.AddWithValue("usuario", _usuarioTce);
        forzar.Parameters.AddWithValue("actividadCerrada", actividadCerrada.Id);
        forzar.Parameters.AddWithValue("actividadAnulada", actividadAnulada.Id);
        // Días de margen a los dos lados: el día de la función sale de now() en Madrid.
        forzar.Parameters.AddWithValue("desdeVencido", _hoy.AddDays(-10));
        forzar.Parameters.AddWithValue("hastaVencido", _hoy.AddDays(-5));
        (await forzar.ExecuteNonQueryAsync()).Should().Be(14,
            "seis «Modificar», dos «Incluir», una Actividad cerrada, una anulada y dos «No aplica» por requisito, para todos y para Pilar");

        (_espana, _francia, _sinPais, _delOtroTec, _sinEmpezar) = (espana.Id, francia.Id, sinPais.Id, delOtroTec.Id, sinEmpezar.Id);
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
    [InlineData("incluir")]
    [InlineData("no aplica")]
    [InlineData("equivalencias")]
    [InlineData("actividades")]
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

    [Theory]
    [InlineData("equivalente activo")]
    [InlineData("equivalencia activa")]
    public async Task Archivar_el_tipo_equivalente_o_el_propio_conserva_el_requisito_y_excluye_las_equivalencias_afectadas(string clave)
    {
        const string requisito = "equivalencia activa";
        async Task<Leida> LeerRequisitoAsync() =>
            (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec))
                .Single(f => f.ContratoAccesoId == _espana && f.RequisitoId == _requisitos[requisito]);

        (await LeerRequisitoAsync()).TiposEquivalentesNombres.Should().Equal("Tipo equivalente activo", "Tipo equivalente activo 2");
        await using (var contexto = Contexto(_tce.Id))
        {
            var tipoId = _tipos[clave];
            var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == tipoId);
            tipo.Archivar(null);
            await contexto.SaveChangesAsync();
        }

        var leido = await LeerRequisitoAsync();
        leido.TipoDocumentoId.Should().Be(_tipos[requisito]);
        if (clave == requisito)
            leido.TiposEquivalentesNombres.Should().BeEmpty("el tipo propio archivado descarta ambas equivalencias");
        else
            leido.TiposEquivalentesNombres.Should().Equal("Tipo equivalente activo 2");

        var dominio = Resolver(await CargarComoTceAsync(_tec.Id), sujetoId: null)
            .Single(n => n.Contrato == _espana && n.Clave == requisito);
        Niveles([leido]).Single().Should().Be(dominio, "el archivo debe excluir las mismas equivalencias en ambas lecturas");
    }

    [Fact]
    public async Task Una_equivalencia_activa_sale_como_texto_y_no_cambia_lo_que_se_pide()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        var datos = await CargarComoTceAsync(_tec.Id);
        var espana = datos.Contratos.Single(c => c.Id == _espana);

        // «Solo texto "también vale"» (2026-12-03): el tipo que se pide es el del requisito, y los equivalentes solo se nombran.
        var conEquivalencia = filas.Where(f => f.ContratoAccesoId == _espana && Clave(f.RequisitoId).StartsWith("equivalencia", StringComparison.Ordinal))
            .ToDictionary(f => Clave(f.RequisitoId));
        conEquivalencia.Keys.Should().BeEquivalentTo("equivalencia activa", "equivalencia retirada");
        conEquivalencia["equivalencia activa"].TipoDocumentoId.Should().Be(_tipos["equivalencia activa"]);
        conEquivalencia["equivalencia activa"].TiposEquivalentesNombres.Should().Equal(
            ["Tipo equivalente activo", "Tipo equivalente activo 2"], "las activas, ordenadas por nombre");
        conEquivalencia["equivalencia retirada"].TiposEquivalentesNombres.Should().BeEmpty("una equivalencia retirada no cubre");
        filas.Where(f => !Clave(f.RequisitoId).StartsWith("equivalencia", StringComparison.Ordinal))
            .Should().OnlyContain(f => f.TiposEquivalentesNombres.Length == 0, "solo esos dos requisitos tienen equivalencias");

        var efectivos = ResolverContrato(datos, espana, EntidadRequisito.Trabajador, sujetoId: null);
        efectivos.Single(e => e.TipoDocumentoId == _tipos["equivalencia activa"]).Niveles.Single().TiposQueLoCubren
            .Should().BeEquivalentTo(new[] { _tipos["equivalencia activa"], _tipos["equivalente activo"], _tipos["equivalente activo 2"] });
        efectivos.Single(e => e.TipoDocumentoId == _tipos["equivalencia retirada"]).Niveles.Single().TiposQueLoCubren
            .Should().BeEquivalentTo(new[] { _tipos["equivalencia retirada"] }, "una equivalencia retirada no cubre");
    }

    [Theory]
    [InlineData("equivalente activo")]
    [InlineData("equivalencia activa")]
    public async Task El_valorador_del_Tenant_TCE_descarta_solo_las_equivalencias_afectadas_por_el_archivo(string clave)
    {
        await using (var escritura = Contexto(_tce.Id))
        {
            var tipoId = _tipos[clave];
            var tipo = await escritura.TiposDocumento.SingleAsync(t => t.Id == tipoId);
            tipo.Archivar(sustituto: null);
            await escritura.SaveChangesAsync();
        }

        await using var lectura = Contexto(_tce.Id);
        var contrato = await lectura.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _espana);
        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(
            lectura, lectura, lectura, contrato.CentroId, [contrato], _hoy, false, CancellationToken.None);
        var pedido = exigencias.Pedidos(contrato.Id, contrato.PaisEmpresaContratista, EntidadRequisito.Trabajador, null)
            .Single(r => r.TipoDocumentoId == _tipos["equivalencia activa"]);

        var esperados = new List<Guid> { pedido.TipoDocumentoId };
        if (clave == "equivalente activo")
            esperados.Add(_tipos["equivalente activo 2"]);
        pedido.Niveles.Single().TiposQueLoCubren.Should().BeEquivalentTo(esperados);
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
    /// La siembra de las ramas que solo se ejercen con datos forzados o poco comunes tiene efecto: sin esto, una siembra que no
    /// llegara a la base dejaría la paridad en verde con las dos reglas de acuerdo en no pedir nada.
    /// </summary>
    [Fact]
    public async Task Las_ramas_poco_comunes_tienen_fila_en_la_siembra()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        var niveles = Niveles(filas);
        Nivel Uno(Guid contrato, string clave) => niveles.Should().ContainSingle(n => n.Contrato == contrato && n.Clave == clave).Subject;

        // País: desconocido pide las dos; en el Trabajador no se lee.
        Uno(_sinPais, "nacional");
        Uno(_sinPais, "extranjero");
        niveles.Should().NotContain(n => (n.Contrato == _espana && n.Clave == "extranjero") || (n.Contrato == _francia && n.Clave == "nacional"));
        foreach (var contrato in new[] { _espana, _francia, _sinPais })
        {
            Uno(contrato, "trabajador nacional");
            Uno(contrato, "trabajador extranjero");
        }

        // Retirados: ni la plantilla ni el requisito alcanzan.
        niveles.Should().NotContain(n => n.Clave == "plantilla inactiva" || n.Clave == "requisito retirado");

        // Ajustes: sin vencimiento quita la tolerancia en un N3 y se ignora en un N1; en un N1 la tolerancia no crece.
        Uno(_espana, "modificado sin vencimiento").Should().Match<Nivel>(n => n.Vigencias == "SinVencimiento:" && n.ToleranciaDias == 0);
        Uno(_francia, "modificado sin vencimiento").ToleranciaDias.Should().Be(10);
        Uno(_espana, "n1 sin vencimiento").Vigencias.Should().Be("Fija:12");
        Uno(_espana, "n1 relaja").Should().Match<Nivel>(n => n.Vigencias == "Fija:6" && n.ToleranciaDias == 0 && n.BloqueaAcceso);

        // Vencidos y borrados no cuentan, ni el ajuste ni el «No aplica» (para todos o para Pilar).
        Uno(_espana, "modificado vencido").BloqueaAcceso.Should().BeFalse();
        Uno(_espana, "modificado borrado").BloqueaAcceso.Should().BeFalse();
        Uno(_espana, "no aplica vencido");
        Uno(_espana, "no aplica borrado");
        filas.Where(f => f.ContratoAccesoId == _espana
                         && (f.RequisitoId == _requisitos["no aplica vencido"] || f.RequisitoId == _requisitos["no aplica borrado"]))
            .Should().OnlyContain(f => f.NoAplicaSujetoIds.Length == 0);

        // «Incluir»: solo en su contrato, también a la Empresa sea cual sea el país, y ni futuro, ni vencido, ni borrado.
        Uno(_espana, "incluido").Should().Match<Nivel>(n => n.Capa == CapaIncluidoEnContrato && n.Vigencias == "LaPoneElDocumento:"
                                                             && n.ToleranciaDias == 0 && n.BloqueaAcceso);
        Uno(_espana, "incluido fija").Should().Match<Nivel>(n => n.Vigencias == "Fija:6" && n.ToleranciaDias == 5 && !n.BloqueaAcceso);
        Uno(_espana, "incluido empresa").Should().Match<Nivel>(n => n.Entidad == nameof(EntidadRequisito.Empresa)
                                                                     && n.Vigencias == "SinVencimiento:" && n.ToleranciaDias == 0);
        niveles.Should().NotContain(n => n.Clave.StartsWith("incluido", StringComparison.Ordinal) && n.Contrato != _espana);
        niveles.Should().NotContain(n => n.Clave == "incluido futuro" || n.Clave == "incluido vencido" || n.Clave == "incluido borrado");
        var incluidoFija = filas.Single(f => f.RequisitoId == _requisitos["incluido fija"]);
        incluidoFija.TiposContratacion.Should().Be((int)TiposContratacion.CuentaAjena, "la máscara del «Incluir» viaja como la de un requisito");
        incluidoFija.NoAplicaSujetoIds.Should().BeEmpty("un «No aplica» nunca quita un nivel incluido");
    }

    /// <summary>
    /// Segundo corte de X-2 (decisión del 2026-12-04): la resolución añade un nivel N3 por cada «Incluir» vigente del contrato y
    /// la aptitud lo exige; la función lo devuelve también, con el id del ajuste y la capa <see cref="CapaIncluidoEnContrato"/>, y
    /// el Tenant TEC lo ve pedido.
    /// </summary>
    [Fact]
    public async Task Un_Incluir_lo_exigen_la_resolucion_y_la_funcion()
    {
        var datos = await CargarComoTceAsync(_tec.Id);
        var espana = datos.Contratos.Single(c => c.Id == _espana);
        ResolverContrato(datos, espana, EntidadRequisito.Trabajador, sujetoId: null)
            .Should().Contain(e => e.TipoDocumentoId == _tipos["incluido"] && e.Niveles.Any(n => n.Requisito == null),
                "la resolución exige el nivel incluido");

        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        filas.Should().ContainSingle(f => f.TipoDocumentoId == _tipos["incluido"]).Which.Should().Match<Leida>(f =>
            f.ContratoAccesoId == _espana && f.RequisitoId == _requisitos["incluido"] && f.CapaPlantilla == CapaIncluidoEnContrato);
    }

    /// <summary>
    /// B15b-5 L3, antes divergencia conocida que fallaba cerrado: la función solo cuenta las Actividades del contrato vigentes hoy
    /// y sin anular, y la aptitud del Tenant TCE (<see cref="ValoradorRequisitoInbound.ActividadCuentaEn"/>, con la que se cargan
    /// aquí las capas) tampoco cuenta otras. En el contrato de España, ni la Demolición cerrada hace cinco días, ni la Excavación
    /// anulada, ni el Izado que empieza dentro de dos días; del contrato que aún no ha empezado, ni su Soldadura ni nada.
    /// </summary>
    [Fact]
    public async Task Una_Actividad_que_no_cuenta_hoy_no_la_exigen_ni_la_resolucion_ni_la_funcion()
    {
        var datos = await CargarComoTceAsync(_tec.Id);
        var espana = datos.Contratos.Single(c => c.Id == _espana);
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        var resueltos = ResolverContrato(datos, espana, EntidadRequisito.Trabajador, sujetoId: null);

        foreach (var clave in new[] { ActividadCerrada, ActividadAnulada, ActividadFutura })
        {
            resueltos.Should().NotContain(e => e.TipoDocumentoId == _tipos[clave], $"la aptitud no cuenta la Actividad «{clave}» hoy");
            filas.Should().NotContain(f => f.TipoDocumentoId == _tipos[clave], $"la función no cuenta la Actividad «{clave}» hoy");
        }

        resueltos.Should().Contain(e => e.TipoDocumentoId == _tipos["actividad"], "control: la Soldadura abierta sigue contando");
        filas.Should().Contain(f => f.ContratoAccesoId == _espana && f.RequisitoId == _requisitos["actividad"],
            "control: una Actividad abierta del mismo contrato sigue contando");

        filas.Should().NotContain(f => f.ContratoAccesoId == _sinEmpezar, "la función no lee un contrato que aún no ha empezado");
        datos.Contratos.Should().NotContain(c => c.Id == _sinEmpezar, "la aptitud tampoco");
        await using var contexto = Contexto(_tce.Id);
        var sinEmpezar = await contexto.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _sinEmpezar);
        var suActividad = await contexto.ActividadesContrato.AsNoTracking().SingleAsync(a => a.ContratoAccesoId == _sinEmpezar);
        suActividad.EstaVigenteEn(_hoy).Should().BeTrue("su ventana propia no tiene límites");
        ValoradorRequisitoInbound.ActividadCuentaEn(suActividad, sinEmpezar, _hoy, ignorarInicioDelContrato: false).Should()
            .BeFalse("en la aptitud, antes de que empiece el contrato su Actividad no vale en él");
    }

    /// <summary>
    /// Paridad de B15b-5 L1, antes divergencia conocida que fallaba abierto: la función no cuenta un ajuste anulado y la
    /// resolución en C# (<c>ResolucionRequisitosPorCapas</c>, con <c>AjusteRequisitoContrato.EstaVigente</c>) tampoco, así
    /// que el «Modificar» anulado que quitaba el bloqueo no lo quita en ninguna de las dos: la aptitud del Tenant TCE y la
    /// lectura del Tenant TEC bloquean por ese nivel.
    /// </summary>
    [Fact]
    public async Task Un_Modificar_anulado_que_relaja_no_lo_aplican_ni_la_resolucion_ni_la_funcion()
    {
        var datos = await CargarComoTceAsync(_tec.Id);
        var espana = datos.Contratos.Single(c => c.Id == _espana);
        ResolverContrato(datos, espana, EntidadRequisito.Trabajador, sujetoId: null)
            .Single(e => e.TipoDocumentoId == _tipos[ModificarAnulado]).Niveles.Should().ContainSingle()
            .Which.BloqueaAcceso.Should().BeTrue("la resolución no aplica el «Modificar» anulado y deja el bloqueo del requisito");

        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        filas.Should().ContainSingle(f => f.ContratoAccesoId == _espana && f.RequisitoId == _requisitos[ModificarAnulado])
            .Which.BloqueaAcceso.Should().BeTrue("la función no cuenta el ajuste anulado y deja el bloqueo del requisito");
        filas.Should().ContainSingle(f => f.ContratoAccesoId == _espana && f.RequisitoId == _requisitos["modificado"])
            .Which.BloqueaAcceso.Should().BeFalse("control: un «Modificar» sin anular sigue quitando el bloqueo");
    }

    /// <summary>La clave del requisito de la plantilla de la Actividad que se cierra en el contrato de España.</summary>
    private const string ActividadCerrada = "actividad cerrada";

    /// <summary>La clave del requisito de la plantilla de la Actividad que se anula en el contrato de España antes de empezar.</summary>
    private const string ActividadAnulada = "actividad anulada";

    /// <summary>La clave del requisito de la plantilla de la Actividad que empieza dentro de dos días en el contrato de España.</summary>
    private const string ActividadFutura = "actividad futura";

    /// <summary>La clave del requisito del Centro cuyo «Modificar» relajante se anula en el contrato de España.</summary>
    private const string ModificarAnulado = "modificado anulado";

    /// <summary>
    /// Los niveles que las dos reglas resuelven distinto a propósito, fuera de la comparación y fijados cada uno en su test de
    /// divergencia conocida. Hoy ninguno: el «Modificar» anulado entró en la comparación con L1 y las Actividades que no cuentan
    /// hoy (cerrada, anulada o futura) con L3.
    /// </summary>
    private static readonly string[] DivergenciasConocidas = [];

    /// <summary>La capa con que la función marca el nivel de un «Incluir» (la pantalla lo enseña como «Exigencia del contrato»).</summary>
    private const string CapaIncluidoEnContrato = "ExigenciaContrato";

    /// <summary>Un nivel exigido, como lo deja cada regla, en la forma en que se comparan.</summary>
    private sealed record Nivel(
        Guid Contrato, string Clave, string Entidad, Guid TipoDocumentoId, string Capa, string Vigencias, int ToleranciaDias,
        bool BloqueaAcceso, string Equivalentes);

    private sealed record Leida(
        Guid ContratoAccesoId, Guid RequisitoId, Guid TipoDocumentoId, string Entidad, string ModoVigencia, int? VigenciaMeses,
        int? ToleranciaDias, bool BloqueaAcceso, string CapaPlantilla, string? ModoVigenciaAdicional, int? VigenciaMesesAdicional,
        Guid[] NoAplicaSujetoIds, string[] TiposEquivalentesNombres, int TiposContratacion);

    /// <summary>Lo que la resolución lee, cargado con el contexto del Tenant TCE para los contratos en que participa un Tenant TEC.</summary>
    private sealed record DatosTce(
        List<ContratoAcceso> Contratos, Dictionary<Guid, List<RequisitoEnCapa>> CapasPorContrato, List<ExcepcionRequisito> Excepciones,
        List<EquivalenciaDocumental> Equivalencias, List<AjusteRequisitoContrato> Ajustes, Dictionary<Guid, string> NombresTipo);

    private static string Vigencias(IEnumerable<VigenciaNivel> vigencias) =>
        string.Join(" | ", vigencias.Select(v => $"{v.Modo}:{v.Meses}").Distinct().Order(StringComparer.Ordinal));

    /// <summary>Los nombres de los tipos equivalentes, en orden ordinal para que la intercalación de la base no cuente.</summary>
    private static string Equivalentes(IEnumerable<string> nombres) => string.Join(" | ", nombres.Order(StringComparer.Ordinal));

    /// <summary>La clave con que se sembró un requisito de plantilla o un «Incluir» (por el id del ajuste).</summary>
    private string Clave(Guid requisito) => _requisitos.Single(r => r.Value == requisito).Key;

    /// <summary>Los niveles que devuelve la función, sin los de <see cref="DivergenciasConocidas"/>.</summary>
    private List<Nivel> Niveles(List<Leida> filas) =>
    [
        .. filas.Where(f => !DivergenciasConocidas.Contains(Clave(f.RequisitoId))).Select(f => new Nivel(
            f.ContratoAccesoId, Clave(f.RequisitoId), f.Entidad, f.TipoDocumentoId, f.CapaPlantilla,
            Vigencias(VigenciasLeidas(f)), f.ToleranciaDias ?? 0, f.BloqueaAcceso, Equivalentes(f.TiposEquivalentesNombres))),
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
    /// Los niveles que la resolución exige en cada contrato y entidad. Sin modelo de contratación, como la aptitud. El nivel de
    /// un «Incluir» no tiene requisito ni capa: se identifica por el ajuste vigente del contrato con ese tipo (la base admite uno
    /// solo) y lleva la capa con que lo marca la función. Los equivalentes son los tipos que cubren el nivel además del suyo.
    /// Fuera, los niveles de <see cref="DivergenciasConocidas"/>, fijados cada uno en su test.
    /// </summary>
    private List<Nivel> Resolver(DatosTce datos, Guid? sujetoId) =>
    [
        .. from contrato in datos.Contratos
           from entidad in Enum.GetValues<EntidadRequisito>()
           from efectivo in ResolverContrato(datos, contrato, entidad, sujetoId)
           from nivel in efectivo.Niveles
           where nivel.Requisito is null || !DivergenciasConocidas.Contains(Clave(nivel.Requisito.Id))
           select new Nivel(
               contrato.Id,
               nivel.Requisito is { } requisito ? Clave(requisito.Id) : Clave(Inclusion(datos, contrato.Id, efectivo.TipoDocumentoId)),
               efectivo.Entidad.ToString(), efectivo.TipoDocumentoId, nivel.Capa?.ToString() ?? CapaIncluidoEnContrato,
               Vigencias(nivel.Vigencias), nivel.ToleranciaDias, nivel.BloqueaAcceso,
               Equivalentes(nivel.TiposQueLoCubren.Where(t => t != efectivo.TipoDocumentoId).Select(t => datos.NombresTipo[t]))),
    ];

    private Guid Inclusion(DatosTce datos, Guid contrato, Guid tipo) =>
        datos.Ajustes.Single(a => a.ContratoAccesoId == contrato && a.Clase == ClaseAjusteRequisito.Incluir
                                  && a.TipoDocumentoId == tipo && a.EstaVigente(_hoy)).Id;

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
        var contratoPorId = contratos.ToDictionary(c => c.Id);
        // La regla de vigencia de la Actividad es la de la aptitud, no una copia: si cambia, esta prueba lo ve.
        var actividades = (await contexto.ActividadesContrato.AsNoTracking().Where(a => contratoIds.Contains(a.ContratoAccesoId))
                .ToListAsync())
            .Where(a => ValoradorRequisitoInbound.ActividadCuentaEn(
                a, contratoPorId[a.ContratoAccesoId], _hoy, ignorarInicioDelContrato: false))
            .ToLookup(a => a.ContratoAccesoId, a => a.ActividadId);
        var riesgos = (await contexto.RiesgosContrato.AsNoTracking().Where(r => contratoIds.Contains(r.ContratoAccesoId) && r.Validado)
                .ToListAsync())
            .ToLookup(r => r.ContratoAccesoId, r => r.RiesgoId);
        var plantillas = await contexto.PlantillasRequisitos.AsNoTracking().Where(p => p.Activa).ToDictionaryAsync(p => p.Id);
        // Copia del criterio privado de ValoradorRequisitoInbound (también excluye al cargar los de vehículo o máquina): si ese
        // criterio cambia, esta prueba no lo ve.
        var requisitos = await contexto.RequisitosPlantilla.AsNoTracking()
            .Where(r => r.Activo && r.Entidad != EntidadRequisito.VehiculoOMaquina).ToListAsync();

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

        var tipos = await contexto.TiposDocumento.AsNoTracking().ToDictionaryAsync(t => t.Id);
        bool Archivado(Guid id) => tipos.TryGetValue(id, out var tipo) && tipo.Archivado;
        var requisitosConTipoArchivado = requisitos.Where(r => Archivado(r.TipoDocumentoId)).Select(r => r.Id).ToHashSet();
        var equivalencias = await contexto.EquivalenciasDocumentales.AsNoTracking().ToListAsync();
        equivalencias.RemoveAll(e => Archivado(e.TipoDocumentoId) || requisitosConTipoArchivado.Contains(e.RequisitoId));

        return new DatosTce(
            contratos, capas,
            await contexto.ExcepcionesRequisito.AsNoTracking().Where(e => contratoIds.Contains(e.ContratoAccesoId)).ToListAsync(),
            equivalencias,
            await contexto.AjustesRequisitoContrato.AsNoTracking().Where(a => contratoIds.Contains(a.ContratoAccesoId)).ToListAsync(),
            tipos.ToDictionary(t => t.Key, t => t.Value.Nombre));
    }

    private async Task<List<Leida>> LeerComoRuntimeAsync(Guid tenant, Guid usuario)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);

        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");

        await using var comando = new NpgsqlCommand(
            """
            SELECT "ContratoAccesoId", "RequisitoId", "TipoDocumentoId", "Entidad", "ModoVigencia", "VigenciaMeses", "ToleranciaDias",
                   "BloqueaAcceso", "CapaPlantilla", "ModoVigenciaAdicional", "VigenciaMesesAdicional", "NoAplicaSujetoIds",
                   "TiposEquivalentesNombres", "TiposContratacion"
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
                lector.GetFieldValue<Guid[]>(11), lector.GetFieldValue<string[]>(12), lector.GetInt32(13)));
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
