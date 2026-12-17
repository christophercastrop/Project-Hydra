using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// B-15b, lectura inversa X-2 (<c>app_inbound_tec_requerimientos()</c>, migración <c>AlineaLecturaRequerimientosTecConCapas</c>)
/// bajo <c>cae_app_runtime</c> con el contexto firmado del Tenant TEC: casos espejo de <c>ResolucionRequisitosPorCapasTests</c> y
/// <c>EvaluadorAptitudInboundTests</c>, para que el Tenant TEC vea pedido en cada contrato de acceso lo que la aptitud del Tenant
/// TCE le exige. Tres contratos Activos del mismo Centro y Cliente empresarial, vinculados al mismo Tenant TEC, que solo se
/// distinguen por el país de la Empresa contratista, sus Actividades y riesgos y sus «No aplica» y ajustes: lo que sale en uno
/// y no en otro lo decide la regla, no el contrato.
/// <para>
/// Fuera de esta prueba: la fusión «Cubre N niveles», que la función no hace; el «Incluir» y las equivalencias, que devuelve desde
/// el segundo corte de X-2 (<c>LecturaRequerimientosTecConInclusionesYEquivalencias</c>) y prueba
/// <c>RequerimientosTecParidadConResolucionPorCapasTests</c>. «Nunca un No aplica sobre un N1» no se
/// siembra: el CHECK y la FK compuesta de <c>ExcepcionesRequisito</c> lo impiden (lo prueba <c>RequisitosOla1BajoRuntimeTests</c>);
/// la guarda de la función la fija <c>LecturaRequerimientosTecTests</c>.
/// </para>
/// <para>
/// B15b-5 (<c>RetirarConFechaAjustesYActividadesContrato</c>): una Actividad del contrato cuenta si está vigente hoy y no está
/// anulada, y un ajuste anulado no cuenta aunque sus fechas cubran hoy.
/// </para>
/// </summary>
public class RequerimientosTecPorCapasBajoRuntimeTests : IAsyncLifetime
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

    /// <summary>Las Actividades del contrato de España con periodo o cierre (B15b-5), por la clave de su requisito.</summary>
    private static readonly string[] ActividadesConPeriodo =
        ["actividad anulada", "actividad cerrada", "actividad cierra luego", "actividad futura"];

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _otroTce = new("Otro Tenant TCE de prueba");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _otroTec = new("Otro Tenant TEC de prueba");
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly Dictionary<string, Guid> _requisitos = [];

    private Guid _centro;
    private Guid _espana;
    private Guid _francia;
    private Guid _sinPais;
    private Guid _pilar;
    private Guid _trabajadorOtroTec;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _otroTce, _tec, _otroTec);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tec.Id))
        {
            var propia = new Empresa("Montajes Moncayo S.L.", "B10380194");
            contexto.Empresas.Add(propia);
            await contexto.SaveChangesAsync();
            var pilar = Trabajador.DeEmpresa(propia.Id, "Pilar", "Sanz Gil", "11111111H");
            contexto.Trabajadores.Add(pilar);
            await contexto.SaveChangesAsync();
            _pilar = pilar.Id;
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
        var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Nave logística de Delta Sur");
        _centro = centro.Id;
        contexto.Centros.Add(centro);
        var soldadura = new ActividadCatalogo("x2-soldadura", "Soldadura");
        var pintura = new ActividadCatalogo("x2-pintura", "Pintura");
        var altura = RiesgoCatalogo.Nuevo("x2-caida-altura", "Caída en altura");
        var electrico = RiesgoCatalogo.Nuevo("x2-electrico", "Riesgo eléctrico");
        contexto.CatalogoActividades.AddRange(soldadura, pintura);
        // B15b-5: Actividades del contrato de España anulada, ya cerrada, que se cierra más adelante y que aún no ha empezado.
        var conPeriodo = ActividadesConPeriodo.ToDictionary(c => c, c => new ActividadCatalogo($"x2-{c.Replace(' ', '-')}", c));
        contexto.CatalogoActividades.AddRange(conPeriodo.Values);
        contexto.CatalogoRiesgos.AddRange(altura, electrico);
        var puesto = PuestoCatalogo.Nuevo("x2-montaje", "Montaje");
        contexto.CatalogoPuestos.Add(puesto);

        var tipos = new Dictionary<string, TipoDocumento>();
        // R-6 niega la tolerancia a un tipo que revela salud, y el constructor deja por defecto la categoría especial de salud:
        // los tipos que llevan tolerancia se crean con datos personales sin salud.
        string[] conTolerancia = ["modificado", "n1 endurece"];
        TipoDocumento Tipo(string clave, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador)
        {
            var tipo = conTolerancia.Contains(clave)
                ? new TipoDocumento($"Tipo {clave}", null, false, tipos.Count, ambito, sensibilidad: SensibilidadDocumental.DatosPersonales)
                : new TipoDocumento($"Tipo {clave}", null, false, tipos.Count, ambito);
            tipos[clave] = tipo;
            contexto.TiposDocumento.Add(tipo);
            return tipo;
        }

        foreach (var clave in new[] { "centro", "actividad", "otra actividad", "riesgo validado", "riesgo propuesto", "no aplica todos",
                     "no aplica sujeto", "no aplica futuro", "modificado", "modificado futuro", "n1 endurece", "n1 relaja", "n1 incomparable",
                     "modificado anulado", "incluido anulado", "permiso de trabajo", "puesto" })
            Tipo(clave);
        foreach (var clave in ActividadesConPeriodo)
            Tipo(clave);
        foreach (var clave in new[] { "nacional", "extranjero", "respaldo" })
            Tipo(clave, AmbitoAplicacion.Empresa);
        var bases = new[] { "endurece", "relaja", "incomparable" }
            .ToDictionary(c => c, c => new RequisitoBase($"x2-n1-{c}", $"Base N1 {c}", "Ley 31/1995", NivelExigencia.N1));
        contexto.CatalogoRequisitosBase.AddRange(bases.Values);
        // Con grupo y sin revelar salud (ver conTolerancia), para que admitan tolerancia (R-6) y la del ajuste se pueda medir.
        foreach (var clave in conTolerancia)
            tipos[clave].EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        await contexto.SaveChangesAsync();

        var deCentro = PlantillaRequisitos.ParaCentro(centro.Id);
        void Pedir(PlantillaRequisitos plantilla, string clave, AtributosRequisito atributos, RequisitoBase? requisitoBase = null) =>
            _requisitos[clave] = plantilla.AnadirRequisito(tipos[clave], requisitoBase, atributos).Id;
        foreach (var clave in new[] { "centro", "no aplica todos", "no aplica sujeto", "no aplica futuro" })
            Pedir(deCentro, clave, Basicos);
        Pedir(deCentro, "nacional", Basicos with { SePideA = DestinatarioRequisito.Nacionales });
        Pedir(deCentro, "extranjero", Basicos with { SePideA = DestinatarioRequisito.Extranjeros });
        Pedir(deCentro, "permiso de trabajo", Basicos with { TiposContratacion = TiposContratacion.Extranjero });
        Pedir(deCentro, "modificado", Basicos with { ToleranciaDias = 10 });
        Pedir(deCentro, "modificado futuro", Basicos);
        Pedir(deCentro, "modificado anulado", Basicos);
        Pedir(deCentro, "n1 endurece", N1Fija with { ToleranciaDias = 15 }, bases["endurece"]);
        Pedir(deCentro, "n1 relaja", N1Fija with { VigenciaMeses = 6 }, bases["relaja"]);
        Pedir(deCentro, "n1 incomparable", N1Fija, bases["incomparable"]);
        var deSoldadura = PlantillaRequisitos.ParaActividad(soldadura);
        Pedir(deSoldadura, "actividad", Basicos);
        var dePintura = PlantillaRequisitos.ParaActividad(pintura);
        Pedir(dePintura, "otra actividad", Basicos);
        var deAltura = PlantillaRequisitos.ParaRiesgo(altura);
        Pedir(deAltura, "riesgo validado", Basicos);
        var deElectrico = PlantillaRequisitos.ParaRiesgo(electrico);
        Pedir(deElectrico, "riesgo propuesto", Basicos);
        var dePuesto = PlantillaRequisitos.ParaPuesto(puesto);
        Pedir(dePuesto, "puesto", Basicos);
        contexto.PlantillasRequisitos.AddRange(deCentro, deSoldadura, dePintura, deAltura, deElectrico, dePuesto);
        foreach (var (clave, actividad) in conPeriodo)
        {
            var dePeriodo = PlantillaRequisitos.ParaActividad(actividad);
            Pedir(dePeriodo, clave, Basicos);
            contexto.PlantillasRequisitos.Add(dePeriodo);
        }

        ContratoAcceso Contrato(string? pais)
        {
            var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, _hoy.AddDays(-10), null, null);
            contrato.FijarPaisEmpresaContratista(pais);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            return contrato;
        }

        var espana = Contrato("ES");
        var francia = Contrato("FR");
        var sinPais = Contrato(null);
        contexto.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorDeltaSur",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow));
        var respaldo = Documento.DeEmpresa(cliente.Id, tipos["respaldo"].Id, _hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
        contexto.Documentos.Add(respaldo);
        await contexto.SaveChangesAsync();

        // Capas: la Soldadura y el riesgo de altura (Validado) son del contrato de España; el riesgo eléctrico solo está propuesto.
        // La Pintura es del contrato de Francia: otro contrato del mismo Centro.
        var riesgoValidado = RiesgoContrato.Proponer(espana.Id, altura, _usuarioTce);
        riesgoValidado.Validar(_usuarioTce, DateTime.UtcNow);
        contexto.ActividadesContrato.AddRange(
            ActividadContrato.Anadir(espana.Id, soldadura, _usuarioTce), ActividadContrato.Anadir(francia.Id, pintura, _usuarioTce));
        var actividadesConPeriodo = conPeriodo.ToDictionary(p => p.Key, p => ActividadContrato.Anadir(espana.Id, p.Value, _usuarioTce));
        contexto.ActividadesContrato.AddRange(actividadesConPeriodo.Values);
        // El inicio aún no lo fija el dominio (B15b-5 es solo esquema): dentro de dos días, el margen de la medianoche.
        contexto.Entry(actividadesConPeriodo["actividad futura"]).Property(a => a.VigenteDesde).CurrentValue = _hoy.AddDays(2);
        contexto.RiesgosContrato.AddRange(riesgoValidado, RiesgoContrato.Proponer(espana.Id, electrico, _usuarioTce));

        // «No aplica» y ajustes, todos del contrato de España.
        var requisitos = await contexto.RequisitosPlantilla.ToDictionaryAsync(r => r.Id);
        RequisitoPlantilla Requisito(string clave) => requisitos[_requisitos[clave]];
        ExcepcionRequisito NoAplica(string clave, Guid? sujeto, DateOnly desde) => ExcepcionRequisito.Marcar(
            espana.Id, Requisito(clave), sujeto, "Visita sin trabajos", "Ana Ruiz", "Directora de PRL", respaldo.Id, _usuarioTce,
            desde, null, desde);
        contexto.ExcepcionesRequisito.AddRange(
            NoAplica("no aplica todos", null, _hoy.AddDays(-2)),
            NoAplica("no aplica sujeto", _pilar, _hoy.AddDays(-2)),
            NoAplica("no aplica sujeto", _trabajadorOtroTec, _hoy.AddDays(-2)),
            NoAplica("no aplica sujeto", Guid.NewGuid(), _hoy.AddDays(-2)),
            // Dos días de margen, como en RequerimientosTecBajoRuntimeTests: el día de la función sale de now().
            NoAplica("no aplica futuro", null, _hoy.AddDays(2)));
        AjusteRequisitoContrato Modificar(string clave, ValoresModificadosRequisito valores, int desdeDias = -2) =>
            AjusteRequisitoContrato.Modificar(espana.Id, Requisito(clave), tipos[clave], valores, "Exigencia del contrato", _usuarioTce,
                _hoy.AddDays(desdeDias), null, _hoy);
        var relaja = Modificar("n1 relaja", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 3, null, null));
        var incomparable = Modificar("n1 incomparable", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, null));
        var modificadoAnulado = Modificar("modificado anulado", new ValoresModificadosRequisito(null, null, null, false));
        var incluidoAnulado = AjusteRequisitoContrato.Incluir(espana.Id, tipos["incluido anulado"], new AtributosInclusionRequisito(
                ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, TiposContratacion.Todos, false, null,
                AmbitoDocumentoRequisito.GeneralTec), "Exigencia del contrato", _usuarioTce, _hoy.AddDays(-2), null, _hoy);
        _requisitos["incluido anulado"] = incluidoAnulado.Id;
        contexto.AjustesRequisitoContrato.AddRange(
            Modificar("modificado", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 5, false)),
            Modificar("n1 endurece", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 5, true)),
            // Empieza dentro de dos días (el margen de la medianoche entre now() y DiaDeNegocio.Hoy()): hoy no cuenta.
            Modificar("modificado futuro", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, false), desdeDias: 2),
            relaja, incomparable, modificadoAnulado, incluidoAnulado);
        await contexto.SaveChangesAsync();

        // El dominio rechaza al crear un «Modificar» que relaja un N1; la lectura lo ignora igual si llega a la base (un requisito
        // que sube a N1 después). Se fuerza con la identidad propietaria, que no pasa por el dominio. Desde B15b-5 la base
        // tampoco deja cambiar los valores de un ajuste ya empezado (D-1 a) ni anularlo: se quita su disparador solo para
        // forzar esos valores y para dejar dos ajustes anulados cuyas fechas cubren hoy, el estado de uno anulado antes de empezar
        // cuando llega su día. Las Actividades se cierran con la transición normal, que el disparador sí admite.
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();
        await using var forzar = new NpgsqlCommand(
            """
            ALTER TABLE "AjustesRequisitoContrato" DISABLE TRIGGER "TR_AjustesRequisitoContrato_RetirarConFecha";
            UPDATE "AjustesRequisitoContrato" SET "VigenciaMeses" = 24, "BloqueaAcceso" = false WHERE "Id" = @relaja;
            UPDATE "AjustesRequisitoContrato" SET "ModoVigencia" = 'LaPoneElDocumento', "VigenciaMeses" = NULL WHERE "Id" = @incomparable;
            UPDATE "AjustesRequisitoContrato"
               SET "AnuladoEnUtc" = now(), "AnuladoPorUsuarioId" = @usuario, "MotivoAnulacion" = 'Ya no hace falta'
             WHERE "Id" IN (@modificadoAnulado, @incluidoAnulado);
            ALTER TABLE "AjustesRequisitoContrato" ENABLE TRIGGER "TR_AjustesRequisitoContrato_RetirarConFecha";
            UPDATE "ActividadesContrato"
               SET "CerradaEnUtc" = now(), "CerradaPorUsuarioId" = @usuario, "MotivoCierre" = 'Fin de los trabajos',
                   "VigenteHasta" = CASE "Id" WHEN @cerrada THEN @ayer WHEN @cierraLuego THEN @luego END
             WHERE "Id" IN (@anulada, @cerrada, @cierraLuego);
            """, propietario);
        forzar.Parameters.AddWithValue("relaja", relaja.Id);
        forzar.Parameters.AddWithValue("incomparable", incomparable.Id);
        forzar.Parameters.AddWithValue("usuario", _usuarioTce);
        forzar.Parameters.AddWithValue("modificadoAnulado", modificadoAnulado.Id);
        forzar.Parameters.AddWithValue("incluidoAnulado", incluidoAnulado.Id);
        forzar.Parameters.AddWithValue("anulada", actividadesConPeriodo["actividad anulada"].Id);
        forzar.Parameters.AddWithValue("cerrada", actividadesConPeriodo["actividad cerrada"].Id);
        forzar.Parameters.AddWithValue("cierraLuego", actividadesConPeriodo["actividad cierra luego"].Id);
        // Dos días de margen a cada lado: el día de la función sale de now() en Madrid.
        forzar.Parameters.AddWithValue("ayer", _hoy.AddDays(-2));
        forzar.Parameters.AddWithValue("luego", _hoy.AddDays(2));
        (await forzar.ExecuteNonQueryAsync()).Should().Be(7, "dos «Modificar» forzados, dos ajustes anulados y tres Actividades cerradas");

        (_espana, _francia, _sinPais) = (espana.Id, francia.Id, sinPais.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Una_edicion_para_altas_posteriores_no_puede_propagar_otro_nivel_a_los_ajustes_anteriores()
    {
        await using var contexto = Contexto(_tce.Id);
        var requisitoId = _requisitos["n1 relaja"];
        var intento = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE public."RequisitosPlantilla"
               SET "Origen" = 'Actividad', "NivelOrigen" = 'N2', "VersionSoloAltasPosteriores" = gen_random_uuid()
             WHERE "Id" = {requisitoId}
            """)).Should().ThrowAsync<PostgresException>();
        intento.Which.ConstraintName.Should().Be("CK_RequisitosPlantilla_NivelVersionado");
    }

    [Fact]
    public async Task Tce_y_Tec_resuelven_la_misma_revision_para_tres_altas_con_fecha_de_inicio_invertida()
    {
        await using var contexto = Contexto(_tce.Id);
        var original = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _espana);
        var plantilla = await contexto.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.Requisitos.Any(r => r.Id == _requisitos["centro"]));
        var requisito = plantilla.Requisitos.Single(r => r.Id == _requisitos["centro"]);
        var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == requisito.TipoDocumentoId);

        async Task<ContratoAcceso> EditarYDarAltaAsync(int meses)
        {
            plantilla.EditarRequisito(requisito.Id, tipo, null, Basicos with
            {
                ModoVigencia = ModoVigenciaRequisito.Fija,
                VigenciaMeses = meses,
                BloqueaAcceso = meses != 6
            });
            contexto.Entry(requisito).Property(r => r.VersionSoloAltasPosteriores).CurrentValue = plantilla.Version;
            await contexto.SaveChangesAsync();
            var nuevo = ContratoAcceso.Crear(original.ClienteEmpresarialId, _centro, original.EmpresaContratistaId,
                _hoy.AddMonths(-meses), null, null);
            nuevo.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(nuevo);
            await contexto.SaveChangesAsync();
            return nuevo;
        }

        var segundo = await EditarYDarAltaAsync(6);
        var tercero = await EditarYDarAltaAsync(12);
        await using var lectura = Contexto(_tce.Id);
        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(lectura, lectura, lectura, _centro,
            [original, segundo, tercero], _hoy, false, CancellationToken.None);
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        foreach (var (contrato, meses) in new (ContratoAcceso, int?)[] { (original, null), (segundo, 6), (tercero, 12) })
        {
            var nivel = exigencias.Pedidos(contrato.Id, contrato.PaisEmpresaContratista, EntidadRequisito.Trabajador, null)
                .SelectMany(r => r.Niveles).Single(n => n.Requisito?.Id == requisito.Id);
            var leida = Fila(filas, contrato.Id, "centro");
            leida.VigenciaMeses.Should().Be(meses);
            nivel.Vigencias.Single().Meses.Should().Be(meses);
            leida.BloqueaAcceso.Should().Be(meses != 6);
            nivel.BloqueaAcceso.Should().Be(leida.BloqueaAcceso);
        }
        filas.Should().NotContain(f => f.ContratoAccesoId == original.Id && f.RequisitoId == _requisitos["no aplica todos"]);
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec)).Should().NotContain(f => f.RequisitoId == requisito.Id);
    }

    [Fact]
    public async Task Las_capas_por_Actividad_y_por_riesgo_Validado_suman_solo_en_su_contrato()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        Capas(filas, _espana).Should().Contain(("actividad", "PorActividad")).And.Contain(("riesgo validado", "PorRiesgo"))
            .And.NotContain(c => c.Clave == "otra actividad", "la Pintura es de otro contrato del mismo Centro")
            .And.NotContain(c => c.Clave == "riesgo propuesto", "un riesgo propuesto no suma (CA-4)");
        Capas(filas, _francia).Should().Contain(("otra actividad", "PorActividad"))
            .And.NotContain(c => c.Clave == "actividad").And.NotContain(c => c.Clave == "riesgo validado");
        Capas(filas, _sinPais).Should().NotContain(c => c.Capa == "PorActividad" || c.Capa == "PorRiesgo");
        Capas(filas, _espana).Should().Contain(("centro", "DeCentro"), "la capa del Centro sigue contando");
        filas.Should().NotContain(f => f.RequisitoId == _requisitos["puesto"], "el puesto nunca es una capa común del contrato");
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.ReadCommitted)]
    public async Task El_permiso_del_Trabajador_extranjero_exige_una_instantanea_suficiente_en_la_transaccion_abierta(
        System.Data.IsolationLevel aislamiento)
    {
        Guid extranjero;
        await using (var tec = Contexto(_tec.Id))
        {
            var empresa = await tec.Empresas.SingleAsync();
            var trabajador = Trabajador.DeEmpresa(empresa.Id, "Luis", "Díaz Gil", "12345678Z");
            trabajador.CambiarTipoContratacion(TipoContratacion.Extranjero);
            extranjero = trabajador.Id;
            tec.Trabajadores.Add(trabajador);
            tec.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
            foreach (var id in new[] { _pilar, extranjero })
                tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                    _tce.Id, _espana, _centro, id, _usuarioTec, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }

        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync(aislamiento);
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tec.Id, tenantOrigenId: _tec.Id, usuarioId: _usuarioTec,
            local: true, transaccion: transaccion);
        var tenant = new TenantActualAmbiental { TenantId = _tec.Id };
        await using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion).Options, new EphemeralDataProtectionProvider(), tenant);
        await contexto.Database.UseTransactionAsync(transaccion);
        var usuario = new CurrentUserServiceFalso(_usuarioTec, Roles.Administrador, _tec.Id, papel: PapelActivo.TenantDeOrigen);
        var consulta = new ObtenerRequerimientosTecQueryHandler(
            new LectorRequerimientosTecEnBase(contexto), contexto, contexto, contexto, contexto, contexto, contexto,
            usuario, new AutorizacionInbound(usuario), new LectorVeredictosTecEnBase(contexto));

        var leer = () => consulta.Handle(new ObtenerRequerimientosTecQuery(), CancellationToken.None);
        if (aislamiento == System.Data.IsolationLevel.ReadCommitted)
        {
            await leer.Should().ThrowAsync<InvalidOperationException>().WithMessage("*REPEATABLE READ*");
            return;
        }
        var filas = await leer();

        IEnumerable<Guid> Sujetos(string clave) => filas
            .Where(f => f.ContratoAccesoId == _espana && f.Niveles.Any(n => n.RequisitoId == _requisitos[clave]))
            .Select(f => f.SujetoId);
        Sujetos("centro").Should().BeEquivalentTo([_pilar, extranjero]);
        Sujetos("no aplica sujeto").Should().Equal([extranjero], "la exención de Pilar se conserva mientras espera confirmación");
        Sujetos("permiso de trabajo").Should().Equal(extranjero);
    }

    [Fact]
    public async Task SePideA_de_la_Empresa_se_lee_con_el_pais_del_contrato_y_sin_pais_se_pide_todo()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        Claves(filas, _espana).Should().Contain("nacional").And.NotContain("extranjero");
        Claves(filas, _francia).Should().Contain("extranjero").And.NotContain("nacional");
        Claves(filas, _sinPais).Should().Contain("nacional").And.Contain("extranjero", "sin país se pide todo (decisión 3 del 2026-12-03)");
    }

    [Fact]
    public async Task Un_No_aplica_vigente_para_todos_quita_el_nivel_solo_en_su_contrato_y_uno_futuro_no()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        Claves(filas, _espana).Should().NotContain("no aplica todos").And.Contain("no aplica futuro");
        Claves(filas, _francia).Should().Contain("no aplica todos", "el «No aplica» es del contrato de España");
    }

    private async Task<Guid[]> SujetosExentosAsync() =>
        Fila(await LeerComoRuntimeAsync(_tec.Id, _usuarioTec), _espana, "no aplica sujeto").NoAplicaSujetoIds;

    private async Task<AsignacionTrabajadorContratoAcceso> AsignarPilarAsync(Guid tenantTce, Guid contrato, Guid centro)
    {
        await using var tec = Contexto(_tec.Id);
        var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
            tenantTce, contrato, centro, _pilar, _usuarioTec, DateTime.UtcNow);
        tec.AsignacionesTrabajadorContratoAcceso.Add(asignacion);
        await tec.SaveChangesAsync();
        return asignacion;
    }

    [Fact]
    public async Task El_No_aplica_solo_se_expone_con_asignacion_PendienteDeConfirmar_o_Confirmada()
    {
        (await SujetosExentosAsync()).Should().BeEmpty("sin asignación");
        var asignacion = await AsignarPilarAsync(_tce.Id, _espana, _centro);
        (await SujetosExentosAsync()).Should().Equal([_pilar], "pendiente de confirmar");
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id)).Should().Be(1);
        (await SujetosExentosAsync()).Should().Equal([_pilar], "confirmada");

        await RechazarConfirmadaAsync(asignacion.Id);
        (await SujetosExentosAsync()).Should().BeEmpty("el rechazo no pone fecha de retirada");
    }

    private async Task RechazarConfirmadaAsync(Guid asignacionId)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tce.Id, tenantOrigenId: _tce.Id, usuarioId: _usuarioTce,
            local: true, transaccion: transaccion);
        await using var rechazo = new NpgsqlCommand(
            "SELECT public.app_inbound_tce_decidir_asignacion(@contrato, @asignacion, false, false)", conexion, transaccion);
        rechazo.Parameters.AddWithValue("contrato", _espana);
        rechazo.Parameters.AddWithValue("asignacion", asignacionId);
        (await rechazo.ExecuteScalarAsync()).Should().Be("RechazadaTrasConfirmar");
        await transaccion.CommitAsync();
    }

    [Fact]
    public async Task Retirar_la_asignacion_oculta_el_No_aplica_aunque_siga_pendiente()
    {
        await AsignarPilarAsync(_tce.Id, _espana, _centro);
        (await SujetosExentosAsync()).Should().Equal([_pilar]);
        await using var tec = Contexto(_tec.Id);
        var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync();
        asignacion.Retirar(_usuarioTec, DateTime.UtcNow);
        await tec.SaveChangesAsync();

        (await SujetosExentosAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("contrato")]
    [InlineData("Tenant TCE")]
    [InlineData("Centro")]
    public async Task Una_asignacion_que_difiere_solo_en_un_dato_del_contrato_no_expone_el_No_aplica(string dato)
    {
        await AsignarPilarAsync(dato == "Tenant TCE" ? _otroTce.Id : _tce.Id,
            dato == "contrato" ? _francia : _espana, dato == "Centro" ? Guid.NewGuid() : _centro);

        (await SujetosExentosAsync()).Should().BeEmpty();
    }

    private async Task<(Guid[] ConFiltro, Guid[] SinFiltro)> PrepararExentosPorAsignacionAsync()
    {
        await using var tec = Contexto(_tec.Id);
        var empresa = await tec.Empresas.SingleAsync();
        AsignacionTrabajadorContratoAcceso Asignar(string nombre, string dni)
        {
            var trabajador = Trabajador.DeEmpresa(empresa.Id, nombre, "Díaz Gil", dni);
            tec.Trabajadores.Add(trabajador);
            var asignacion = AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, _espana, _centro, trabajador.Id, _usuarioTec, DateTime.UtcNow);
            tec.AsignacionesTrabajadorContratoAcceso.Add(asignacion);
            return asignacion;
        }

        var rechazada = Asignar("Ana", "22222222J");
        var confirmada = Asignar("Luis", "33333333P");
        await tec.SaveChangesAsync();
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id)).Should().Be(2);
        await RechazarConfirmadaAsync(rechazada.Id);

        var pendiente = Asignar("Eva", "44444444A");
        var retirada = Asignar("Juan", "55555555K");
        await tec.SaveChangesAsync();
        retirada.Retirar(_usuarioTec, DateTime.UtcNow);
        await tec.SaveChangesAsync();

        await using var tce = Contexto(_tce.Id);
        var requisitoId = _requisitos["no aplica sujeto"];
        var requisito = await tce.RequisitosPlantilla.SingleAsync(r => r.Id == requisitoId);
        var respaldoId = await tce.ExcepcionesRequisito
            .Where(e => e.ContratoAccesoId == _espana && e.RequisitoId == requisitoId && e.SujetoId == _pilar)
            .Select(e => e.DocumentoRespaldoId).SingleAsync();
        Guid[] sujetos = [rechazada.TrabajadorId, retirada.TrabajadorId, pendiente.TrabajadorId, confirmada.TrabajadorId];
        foreach (var sujeto in sujetos)
            tce.ExcepcionesRequisito.Add(ExcepcionRequisito.Marcar(
                _espana, requisito, sujeto, "Visita sin trabajos", "Ana Ruiz", "Directora de PRL", respaldoId, _usuarioTce,
                _hoy.AddDays(-2), null, _hoy.AddDays(-2)));
        await tce.SaveChangesAsync();

        // Pilar ya tiene un «No aplica» y sigue sin asignación al contrato.
        return ([pendiente.TrabajadorId, confirmada.TrabajadorId], [_pilar, .. sujetos]);
    }

    [Fact]
    public async Task El_Down_restaura_la_funcion_de_reingreso_y_el_Up_solo_acota_los_sujetos_exentos()
    {
        var exentos = await PrepararExentosPorAsignacionAsync();
        var migracion = new RestringeNoAplicaALasAsignacionesDelContratoTec();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();

        async Task AplicarAsync(string sql)
        {
            await using var comando = new NpgsqlCommand(sql, conexion);
            await comando.ExecuteNonQueryAsync();
        }

        async Task<(string Definicion, string Propietario, string Permisos)> CatalogoAsync()
        {
            await using var comando = new NpgsqlCommand(
                """
                SELECT pg_catalog.pg_get_functiondef(p.oid), pg_catalog.pg_get_userbyid(p.proowner), p.proacl::text
                  FROM pg_catalog.pg_proc p WHERE p.oid = 'public.app_inbound_tec_requerimientos()'::regprocedure
                """.ReplaceLineEndings("\n"), conexion);
            await using var lector = await comando.ExecuteReaderAsync();
            (await lector.ReadAsync()).Should().BeTrue();
            return (lector.GetString(0), lector.GetString(1), lector.GetString(2));
        }

        // El clon es exclusivo. Cada cambio debe ser visible desde la conexión de cae_app_runtime.
        var porAlta = new RevisionRequisitoPorAltaTec();
        var conRevisiones = await CatalogoAsync();
        (await SujetosExentosAsync()).Should().BeEquivalentTo(exentos.ConFiltro);
        await using (var transaccion = await conexion.BeginTransactionAsync())
        {
            foreach (var operacion in porAlta.DownOperations.Cast<SqlOperation>())
                await AplicarAsync(operacion.Sql);
            await transaccion.CommitAsync();
        }
        var migrada = await CatalogoAsync();
        migrada.Propietario.Should().Be(conRevisiones.Propietario);
        migrada.Permisos.Should().Be(conRevisiones.Permisos);
        migrada.Definicion.Should().NotContain("HistorialEdiciones");
        conRevisiones.Definicion.Should().Contain("HistorialEdiciones");
        (await SujetosExentosAsync()).Should().BeEquivalentTo(exentos.ConFiltro);
        var anterior = new AnadeTratamientoRequisitosReingresoInbound().UpOperations.OfType<SqlOperation>()
            .Single(o => o.Sql.Contains("CREATE FUNCTION public.app_inbound_tec_requerimientos()", StringComparison.Ordinal));
        await AplicarAsync(anterior.Sql);
        var conReingreso = await CatalogoAsync();
        migrada.Propietario.Should().Be(conReingreso.Propietario);
        migrada.Permisos.Should().Be(conReingreso.Permisos);
        (await SujetosExentosAsync()).Should().BeEquivalentTo(exentos.SinFiltro, "la definición anterior no exige asignación");

        var up = migracion.UpOperations.Cast<SqlOperation>().Single().Sql;
        await AplicarAsync(up);
        (await CatalogoAsync()).Should().Be(migrada);
        (await SujetosExentosAsync()).Should().BeEquivalentTo(exentos.ConFiltro);
        await AplicarAsync(migracion.DownOperations.Cast<SqlOperation>().Single().Sql);
        (await CatalogoAsync()).Should().Be(conReingreso);
        (await SujetosExentosAsync()).Should().BeEquivalentTo(exentos.SinFiltro);
        await AplicarAsync(up);
        (await CatalogoAsync()).Should().Be(migrada);
        (await SujetosExentosAsync()).Should().BeEquivalentTo(exentos.ConFiltro);
        foreach (var operacion in porAlta.UpOperations.Cast<SqlOperation>())
            await AplicarAsync(operacion.Sql);
        (await CatalogoAsync()).Should().Be(conRevisiones);
        (await SujetosExentosAsync()).Should().BeEquivalentTo(exentos.ConFiltro);
    }

    [Fact]
    public async Task Un_No_aplica_de_un_Trabajador_solo_lista_Trabajadores_del_propio_Tenant_TEC()
    {
        await using (var tec = Contexto(_tec.Id))
        {
            var empresa = await tec.Empresas.SingleAsync();
            var otro = Trabajador.DeEmpresa(empresa.Id, "Luis", "Díaz Gil", "12345678Z");
            tec.Trabajadores.Add(otro);
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, _espana, _centro, otro.Id, _usuarioTec, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }
        (await SujetosExentosAsync()).Should().BeEmpty("la asignación de Luis no habilita la exención de Pilar");

        await AsignarPilarAsync(_tce.Id, _espana, _centro);
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        var nivel = Fila(filas, _espana, "no aplica sujeto");
        nivel.NoAplicaSujetoIds.Should().Equal([_pilar],
            "ni el Trabajador de otro Tenant TEC ni un sujeto desconocido salen de la base");
        Fila(filas, _francia, "no aplica sujeto").NoAplicaSujetoIds.Should().BeEmpty();
        filas.Where(f => f.RequisitoId != _requisitos["no aplica sujeto"]).Should().AllSatisfy(f => f.NoAplicaSujetoIds.Should().BeEmpty());
    }

    [Fact]
    public async Task Un_Modificar_vigente_sustituye_los_valores_de_su_nivel_solo_en_su_contrato()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        Fila(filas, _espana, "modificado").Should().BeEquivalentTo(new
        {
            ModoVigencia = "Fija",
            VigenciaMeses = (int?)6,
            ToleranciaDias = (int?)5,
            BloqueaAcceso = false,
            ModoVigenciaAdicional = (string?)null,
        }, "fuera de un N1 el ajuste sustituye: la tolerancia es la suya, no la menor");
        Fila(filas, _francia, "modificado").Should().BeEquivalentTo(new
        {
            ModoVigencia = "LaPoneElDocumento",
            VigenciaMeses = (int?)null,
            ToleranciaDias = (int?)10,
            BloqueaAcceso = true,
        });
        Fila(filas, _espana, "modificado futuro").Should().BeEquivalentTo(new
        {
            ModoVigencia = "LaPoneElDocumento",
            VigenciaMeses = (int?)null,
            ToleranciaDias = (int?)null,
            BloqueaAcceso = true,
        }, "un ajuste que aún no ha empezado no cuenta hoy");
    }

    [Fact]
    public async Task En_un_N1_el_Modificar_solo_endurece_y_lo_que_relajaria_se_ignora()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        Fila(filas, _espana, "n1 endurece").Should().BeEquivalentTo(new
        {
            ModoVigencia = "Fija",
            VigenciaMeses = (int?)12,
            ModoVigenciaAdicional = "Fija",
            VigenciaMesesAdicional = (int?)6,
            ToleranciaDias = (int?)5,
            BloqueaAcceso = true,
        }, "la vigencia que endurece se suma a la del requisito y la tolerancia es la menor de las dos (15 y 5)");
        Fila(filas, _francia, "n1 endurece").ToleranciaDias.Should().Be(15);
        Fila(filas, _espana, "n1 relaja").Should().BeEquivalentTo(new
        {
            ModoVigencia = "Fija",
            VigenciaMeses = (int?)6,
            ModoVigenciaAdicional = (string?)null,
            ToleranciaDias = (int?)null,
            BloqueaAcceso = true,
        }, "24 meses y dejar de bloquear relajarían un N1: se ignoran campo a campo");
        Fila(filas, _espana, "n1 incomparable").Should().BeEquivalentTo(new
        {
            ModoVigencia = "Fija",
            VigenciaMeses = (int?)12,
            ModoVigenciaAdicional = "LaPoneElDocumento",
            VigenciaMesesAdicional = (int?)null,
        }, "entre «Lo pone el documento» y «Fija» ninguna es más exigente: cuentan las dos");
        Fila(filas, _francia, "n1 endurece").ModoVigenciaAdicional.Should().BeNull();
    }

    [Fact]
    public async Task B15b5_una_Actividad_del_contrato_cuenta_si_esta_vigente_hoy_y_no_esta_anulada()
    {
        var claves = Claves(await LeerComoRuntimeAsync(_tec.Id, _usuarioTec), _espana);

        claves.Should().Contain("actividad", "abierta y sin inicio, vale desde el inicio del contrato")
            .And.Contain("actividad cierra luego", "cerrada con un fin que aún no ha llegado, vale hoy")
            .And.NotContain("actividad anulada", "cerrada sin fin, no vale ningún día")
            .And.NotContain("actividad cerrada", "su fin ya pasó")
            .And.NotContain("actividad futura", "aún no ha empezado");
    }

    [Fact]
    public async Task B15b5_un_ajuste_anulado_no_cuenta_aunque_sus_fechas_cubran_hoy()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        Fila(filas, _espana, "modificado anulado").BloqueaAcceso.Should().BeTrue("anulado, el «Modificar» no quita el bloqueo del requisito");
        filas.Should().NotContain(f => f.RequisitoId == _requisitos["incluido anulado"], "un «Incluir» anulado no se pide");
    }

    [Fact]
    public async Task Otro_Tenant_TEC_no_ve_nada_aunque_uno_de_sus_Trabajadores_tenga_un_No_aplica()
    {
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty();
    }

    private sealed record Leida(
        Guid ContratoAccesoId, Guid RequisitoId, string ModoVigencia, int? VigenciaMeses, int? ToleranciaDias, bool BloqueaAcceso,
        string CapaPlantilla, string? ModoVigenciaAdicional, int? VigenciaMesesAdicional, Guid[] NoAplicaSujetoIds);

    private string Clave(Guid requisito) => _requisitos.Single(r => r.Value == requisito).Key;

    private List<string> Claves(List<Leida> filas, Guid contrato) =>
        filas.Where(f => f.ContratoAccesoId == contrato).Select(f => Clave(f.RequisitoId)).ToList();

    private List<(string Clave, string Capa)> Capas(List<Leida> filas, Guid contrato) =>
        filas.Where(f => f.ContratoAccesoId == contrato).Select(f => (Clave(f.RequisitoId), f.CapaPlantilla)).ToList();

    private Leida Fila(List<Leida> filas, Guid contrato, string clave) =>
        filas.Should().ContainSingle(f => f.ContratoAccesoId == contrato && f.RequisitoId == _requisitos[clave]).Subject;

    private async Task<List<Leida>> LeerComoRuntimeAsync(Guid tenant, Guid usuario)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);

        await using var comando = new NpgsqlCommand(
            """
            SELECT "ContratoAccesoId", "RequisitoId", "ModoVigencia", "VigenciaMeses", "ToleranciaDias", "BloqueaAcceso",
                   "CapaPlantilla", "ModoVigenciaAdicional", "VigenciaMesesAdicional", "NoAplicaSujetoIds"
              FROM public.app_inbound_tec_requerimientos();
            """, conexion, transaccion);
        var filas = new List<Leida>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
        {
            filas.Add(new Leida(
                lector.GetGuid(0), lector.GetGuid(1), lector.GetString(2), lector.IsDBNull(3) ? null : lector.GetInt32(3),
                lector.IsDBNull(4) ? null : lector.GetInt32(4), lector.GetBoolean(5), lector.GetString(6),
                lector.IsDBNull(7) ? null : lector.GetString(7), lector.IsDBNull(8) ? null : lector.GetInt32(8),
                lector.GetFieldValue<Guid[]>(9)));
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
