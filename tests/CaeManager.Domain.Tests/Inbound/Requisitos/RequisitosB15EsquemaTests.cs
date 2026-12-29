using System.Text.Json;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Requisitos;

/// <summary>
/// Esquema de B-15 (capas del contrato de acceso): Actividades y riesgos del contrato (Q-5, CA-4), país de la Empresa
/// contratista (decisión del 2026-11-14) y ajustes por contrato y requisito (capa 5, CA-1). Los tipos de documento, las
/// Actividades y los riesgos son inventados.
/// </summary>
public class RequisitosB15EsquemaTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 2);
    private static readonly Guid Contrato = Guid.NewGuid();
    private static readonly Guid Autor = Guid.NewGuid();

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private static readonly AtributosInclusionRequisito Inclusion = new(
        ModoVigenciaRequisito.Fija, VigenciaMeses: 12, ToleranciaDias: null, BloqueaAcceso: true, TiposContratacion.Todos,
        BloqueaPago: true, Criterio: null, AmbitoDocumentoRequisito.EspecificoTce);

    private static TipoDocumento Tipo(
        AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador, GrupoTipoDocumento? grupo = GrupoTipoDocumento.RelacionLaboral)
    {
        var tipo = new TipoDocumento("Tipo de prueba", null, false, 0, ambito, sensibilidad: SensibilidadDocumental.DatosPersonales);
        tipo.EstablecerGrupo(grupo);
        return tipo;
    }

    private static (RequisitoPlantilla Requisito, TipoDocumento Tipo) Requisito(
        TipoDocumento? tipo = null, OrigenRequisito origen = OrigenRequisito.PropioTenant, NivelExigencia? nivelBase = null,
        ModoVigenciaRequisito modo = ModoVigenciaRequisito.LaPoneElDocumento)
    {
        var elTipo = tipo ?? Tipo();
        var requisitoBase = nivelBase is { } nivel ? new RequisitoBase($"base-{nivel}".ToLowerInvariant(), "Base", "Fundamento", nivel) : null;
        var requisito = PlantillaRequisitos.ParaCentro(Guid.NewGuid())
            .AnadirRequisito(elTipo, requisitoBase, Basicos with { Origen = origen, ModoVigencia = modo });
        return (requisito, elTipo);
    }

    /// <summary>Solo se edita un ajuste que aún no ha empezado (B15b-5, D-1 a): los que se editan empiezan mañana.</summary>
    private static readonly DateOnly Manana = Hoy.AddDays(1);

    private static AjusteRequisitoContrato Modificacion(
        ValoresModificadosRequisito valores, (RequisitoPlantilla Requisito, TipoDocumento Tipo)? requisito = null,
        string motivo = "Trabajos en altura más frecuentes en este contrato", DateOnly? hasta = null, DateOnly? desde = null)
    {
        var (r, t) = requisito ?? Requisito();
        return AjusteRequisitoContrato.Modificar(Contrato, r, t, valores, motivo, Autor, desde ?? Hoy, hasta, Hoy);
    }

    private static ValoresModificadosRequisito SoloBloqueo => new(null, null, null, BloqueaAcceso: false);

    // ---- Actividades y riesgos del contrato ----

    [Fact]
    public void Una_Actividad_activa_se_anade_con_quien_la_anade()
    {
        var actividad = new ActividadCatalogo("soldadura", "Soldadura");

        var enContrato = ActividadContrato.Anadir(Contrato, actividad, Autor);

        enContrato.ContratoAccesoId.Should().Be(Contrato);
        enContrato.ActividadId.Should().Be(actividad.Id);
        enContrato.AnadidaPorUsuarioId.Should().Be(Autor);
    }

    [Fact]
    public void Una_Actividad_retirada_del_catalogo_no_se_anade()
    {
        var actividad = new ActividadCatalogo("soldadura", "Soldadura");
        actividad.Retirar();

        FluentActions.Invoking(() => ActividadContrato.Anadir(Contrato, actividad, Autor)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => ActividadContrato.Anadir(Guid.Empty, new ActividadCatalogo("pintura", "Pintura"), Autor))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ActividadContrato.Anadir(Contrato, new ActividadCatalogo("pintura", "Pintura"), Guid.Empty))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Un_riesgo_propuesto_no_esta_validado_y_validar_deja_quien_y_cuando()
    {
        var riesgo = RiesgoContrato.Proponer(Contrato, RiesgoCatalogo.Nuevo("caida-altura", "Caída en altura"), Autor);

        riesgo.Validado.Should().BeFalse();
        riesgo.ValidadoPorUsuarioId.Should().BeNull();
        riesgo.ValidadoEnUtc.Should().BeNull();
        riesgo.PropuestoPorUsuarioId.Should().Be(Autor);

        var gestor = Guid.NewGuid();
        var ahora = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
        riesgo.Validar(gestor, ahora).Should().BeTrue();

        riesgo.Validado.Should().BeTrue();
        riesgo.ValidadoPorUsuarioId.Should().Be(gestor);
        riesgo.ValidadoEnUtc.Should().Be(ahora);
    }

    [Fact]
    public void Validar_dos_veces_no_cambia_quien_ni_cuando()
    {
        var riesgo = RiesgoContrato.Proponer(Contrato, RiesgoCatalogo.Nuevo("caida-altura", "Caída en altura"), Autor);
        var primero = Guid.NewGuid();
        var ahora = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
        riesgo.Validar(primero, ahora);

        riesgo.Validar(Guid.NewGuid(), ahora.AddHours(1)).Should().BeFalse();

        riesgo.ValidadoPorUsuarioId.Should().Be(primero);
        riesgo.ValidadoEnUtc.Should().Be(ahora);
        FluentActions.Invoking(() => riesgo.Validar(Guid.Empty, ahora)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Un_riesgo_retirado_del_catalogo_no_se_propone()
    {
        var riesgo = RiesgoCatalogo.Nuevo("caida-altura", "Caída en altura");
        riesgo.Retirar();

        FluentActions.Invoking(() => RiesgoContrato.Proponer(Contrato, riesgo, Autor)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => RiesgoContrato.Proponer(Contrato, RiesgoCatalogo.Nuevo("ruido", "Ruido"), Guid.Empty))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Descartar_deja_quien_y_cuando_es_idempotente_y_excluye_validar()
    {
        var ahora = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
        var descartado = RiesgoContrato.Proponer(Contrato, RiesgoCatalogo.Nuevo("ruido", "Ruido"), Autor);
        var gestor = Guid.NewGuid();

        descartado.Descartar(gestor, ahora).Should().BeTrue();
        descartado.Descartar(Guid.NewGuid(), ahora.AddHours(1)).Should().BeFalse();

        descartado.Descartado.Should().BeTrue();
        descartado.DescartadoPorUsuarioId.Should().Be(gestor);
        descartado.DescartadoEnUtc.Should().Be(ahora);
        FluentActions.Invoking(() => descartado.Validar(gestor, ahora)).Should().Throw<InvalidOperationException>();

        var validado = RiesgoContrato.Proponer(Contrato, RiesgoCatalogo.Nuevo("ruido", "Ruido"), Autor);
        validado.Validar(gestor, ahora);
        FluentActions.Invoking(() => validado.Descartar(gestor, ahora)).Should().Throw<InvalidOperationException>();
        validado.Descartado.Should().BeFalse();
    }

    [Fact]
    public void Solo_el_riesgo_otro_lleva_descripcion_y_la_lleva_siempre()
    {
        var otro = RiesgoCatalogo.Otro("otro", "Otro riesgo");

        RiesgoContrato.Proponer(Contrato, otro, Autor, "  Atmósfera explosiva por disolventes  ").DescripcionOtro
            .Should().Be("Atmósfera explosiva por disolventes");
        FluentActions.Invoking(() => RiesgoContrato.Proponer(Contrato, otro, Autor)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => RiesgoContrato.Proponer(Contrato, otro, Autor, "   ")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => RiesgoContrato.Proponer(Contrato, otro, Autor, new string('x', RiesgoContrato.LongitudMaximaDescripcionOtro + 1)))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => RiesgoContrato.Proponer(Contrato, RiesgoCatalogo.Nuevo("ruido", "Ruido"), Autor, "Ruido"))
            .Should().Throw<ArgumentException>();
        RiesgoContrato.Proponer(Contrato, RiesgoCatalogo.Nuevo("ruido", "Ruido"), Autor).DescripcionOtro.Should().BeNull();
    }

    // ---- País de la Empresa contratista ----

    private static ContratoAcceso NuevoContrato() =>
        ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Hoy.AddDays(-30), null, null);

    [Theory]
    [InlineData("es", "ES")]
    [InlineData(" PT ", "PT")]
    [InlineData("Fr", "FR")]
    public void El_pais_se_guarda_en_mayusculas(string pais, string esperado)
    {
        var contrato = NuevoContrato();

        contrato.FijarPaisEmpresaContratista(pais).Should().BeTrue();

        contrato.PaisEmpresaContratista.Should().Be(esperado);
    }

    [Theory]
    [InlineData("E")]
    [InlineData("ESP")]
    [InlineData("E1")]
    [InlineData("Ñ1")]
    [InlineData("ÑA")]
    public void Un_pais_que_no_son_dos_letras_ISO_se_rechaza(string pais)
    {
        FluentActions.Invoking(() => NuevoContrato().FijarPaisEmpresaContratista(pais)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Nulo_o_en_blanco_es_desconocido_y_repetir_el_pais_no_cambia_nada()
    {
        var contrato = NuevoContrato();
        contrato.PaisEmpresaContratista.Should().BeNull("un contrato nace sin país: desconocido");

        contrato.FijarPaisEmpresaContratista("ES").Should().BeTrue();
        contrato.FijarPaisEmpresaContratista("es").Should().BeFalse();
        contrato.FijarPaisEmpresaContratista("  ").Should().BeTrue();

        contrato.PaisEmpresaContratista.Should().BeNull();
    }

    [Fact]
    public void Un_contrato_finalizado_no_cambia_de_pais()
    {
        var contrato = NuevoContrato();
        contrato.Finalizar(Hoy);

        FluentActions.Invoking(() => contrato.FijarPaisEmpresaContratista("ES")).Should().Throw<InvalidOperationException>();
    }

    // ---- Ajuste de modificación ----

    [Fact]
    public void Una_modificacion_copia_el_nivel_del_requisito_y_guarda_solo_lo_que_cambia()
    {
        var requisito = Requisito(origen: OrigenRequisito.Convenio, nivelBase: NivelExigencia.N2);

        var ajuste = Modificacion(SoloBloqueo, requisito);

        ajuste.Clase.Should().Be(ClaseAjusteRequisito.Modificar);
        ajuste.RequisitoId.Should().Be(requisito.Requisito.Id);
        ajuste.NivelOrigenRequisito.Should().Be(NivelExigencia.N2);
        ajuste.BloqueaAcceso.Should().BeFalse();
        ajuste.ModoVigencia.Should().BeNull();
        ajuste.ToleranciaDias.Should().BeNull();
        ajuste.TipoDocumentoId.Should().BeNull();
        ajuste.Entidad.Should().BeNull();
        ajuste.TiposContratacion.Should().BeNull();
        ajuste.AutorUsuarioId.Should().Be(Autor);
        ajuste.Motivo.Should().Be("Trabajos en altura más frecuentes en este contrato");
    }

    // Sobre un N1, un «Modificar» solo endurece (B-15b, decisión del 2026-12-03, opción A).

    private static (RequisitoPlantilla Requisito, TipoDocumento Tipo) N1(
        ModoVigenciaRequisito modo, int? meses = null, int? tolerancia = null, bool bloquea = true)
    {
        var tipo = Tipo();
        var requisito = PlantillaRequisitos.ParaCentro(Guid.NewGuid()).AnadirRequisito(
            tipo, new RequisitoBase("base-n1", "Base", "Fundamento", NivelExigencia.N1),
            Basicos with { Origen = OrigenRequisito.LegalN1, ModoVigencia = modo, VigenciaMeses = meses, ToleranciaDias = tolerancia, BloqueaAcceso = true });
        if (!bloquea) // Simula un N1 anterior a la guarda de adopción.
            typeof(RequisitoPlantilla).GetProperty(nameof(RequisitoPlantilla.BloqueaAcceso))!.SetValue(requisito, false);
        return (requisito, tipo);
    }

    public static TheoryData<ModoVigenciaRequisito, int?, ModoVigenciaRequisito, int?> VigenciasQueEndurecen => new()
    {
        { ModoVigenciaRequisito.Fija, 12, ModoVigenciaRequisito.Fija, 6 },
        { ModoVigenciaRequisito.Fija, 12, ModoVigenciaRequisito.Fija, 12 },
        { ModoVigenciaRequisito.SinVencimiento, null, ModoVigenciaRequisito.Fija, 24 },
        { ModoVigenciaRequisito.SinVencimiento, null, ModoVigenciaRequisito.LaPoneElDocumento, null },
        { ModoVigenciaRequisito.LaPoneElDocumento, null, ModoVigenciaRequisito.LaPoneElDocumento, null },
    };

    [Theory]
    [MemberData(nameof(VigenciasQueEndurecen))]
    public void Sobre_un_N1_se_acepta_la_vigencia_que_endurece_con_cualquier_evidencia(
        ModoVigenciaRequisito modo, int? meses, ModoVigenciaRequisito nuevoModo, int? nuevosMeses)
    {
        var ajuste = Modificacion(new ValoresModificadosRequisito(nuevoModo, nuevosMeses, null, null), N1(modo, meses));

        ajuste.NivelOrigenRequisito.Should().Be(NivelExigencia.N1);
        ajuste.ModoVigencia.Should().Be(nuevoModo);
    }

    public static TheoryData<ModoVigenciaRequisito, int?, ModoVigenciaRequisito, int?> VigenciasQueNoEndurecenSiempre => new()
    {
        { ModoVigenciaRequisito.Fija, 12, ModoVigenciaRequisito.Fija, 24 },
        { ModoVigenciaRequisito.Fija, 12, ModoVigenciaRequisito.LaPoneElDocumento, null },
        { ModoVigenciaRequisito.LaPoneElDocumento, null, ModoVigenciaRequisito.Fija, 6 },
        { ModoVigenciaRequisito.Fija, 12, ModoVigenciaRequisito.SinVencimiento, null },
        { ModoVigenciaRequisito.LaPoneElDocumento, null, ModoVigenciaRequisito.SinVencimiento, null },
    };

    [Theory]
    [MemberData(nameof(VigenciasQueNoEndurecenSiempre))]
    public void Sobre_un_N1_se_rechaza_la_vigencia_que_no_endurece_con_cualquier_evidencia(
        ModoVigenciaRequisito modo, int? meses, ModoVigenciaRequisito nuevoModo, int? nuevosMeses)
    {
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(nuevoModo, nuevosMeses, null, null), N1(modo, meses)))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Sobre_un_N1_la_tolerancia_no_crece_y_el_bloqueo_no_se_quita()
    {
        var conTolerancia = N1(ModoVigenciaRequisito.Fija, 12, tolerancia: 15);
        Modificacion(new ValoresModificadosRequisito(null, null, 15, null), conTolerancia).ToleranciaDias.Should().Be(15);
        Modificacion(new ValoresModificadosRequisito(null, null, 0, null), conTolerancia).ToleranciaDias.Should().Be(0);
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(null, null, 16, null), conTolerancia))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(null, null, 1, null), N1(ModoVigenciaRequisito.Fija, 12)))
            .Should().Throw<InvalidOperationException>("sin tolerancia en el requisito, cualquier tolerancia la hace crecer");

        Modificacion(new ValoresModificadosRequisito(null, null, null, true), N1(ModoVigenciaRequisito.LaPoneElDocumento, bloquea: false))
            .BloqueaAcceso.Should().BeTrue("pasar a bloquear endurece");
        FluentActions.Invoking(() => Modificacion(SoloBloqueo, N1(ModoVigenciaRequisito.LaPoneElDocumento)))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Un_ajuste_no_escribe_falso_ni_sobre_un_N1_antiguo_en_aviso()
    {
        var fila = N1(ModoVigenciaRequisito.LaPoneElDocumento, bloquea: false);
        FluentActions.Invoking(() => Modificacion(SoloBloqueo, fila)).Should().Throw<InvalidOperationException>();
        var ajuste = Modificacion(new ValoresModificadosRequisito(null, null, null, true), fila, desde: Manana);
        FluentActions.Invoking(() => ajuste.EditarModificacion(fila.Requisito, fila.Tipo, SoloBloqueo, "Motivo", Manana, null, Hoy))
            .Should().Throw<InvalidOperationException>();
        ajuste.BloqueaAcceso.Should().BeTrue();
    }

    [Fact]
    public void Editar_una_modificacion_sobre_un_N1_tampoco_la_relaja()
    {
        var (requisito, tipo) = N1(ModoVigenciaRequisito.Fija, 12);
        var ajuste = Modificacion(new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, null), (requisito, tipo), desde: Manana);

        FluentActions.Invoking(() => ajuste.EditarModificacion(requisito, tipo,
                new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 18, null, null), "Motivo", Manana, null, Hoy))
            .Should().Throw<InvalidOperationException>();
        ajuste.VigenciaMeses.Should().Be(6);
    }

    [Fact]
    public void Una_modificacion_cambia_algo()
    {
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(null, null, null, null)))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(null, 6, null, null)))
            .Should().Throw<ArgumentException>("unos meses sin vigencia fija no cambian nada");
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(null, 6, null, false)))
            .Should().Throw<ArgumentException>("los meses van con el modo: sin modo no se sustituyen");
    }

    [Theory]
    [InlineData(ModoVigenciaRequisito.Fija, null)]
    [InlineData(ModoVigenciaRequisito.Fija, 0)]
    [InlineData(ModoVigenciaRequisito.Fija, AtributosRequisito.VigenciaMaximaMeses + 1)]
    [InlineData(ModoVigenciaRequisito.LaPoneElDocumento, 12)]
    [InlineData(ModoVigenciaRequisito.SinVencimiento, 12)]
    public void La_vigencia_modificada_sigue_las_reglas_del_requisito(ModoVigenciaRequisito modo, int? meses)
    {
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(modo, meses, null, null)))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void La_vigencia_fija_con_meses_en_rango_se_guarda()
    {
        var ajuste = Modificacion(new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, null));

        ajuste.ModoVigencia.Should().Be(ModoVigenciaRequisito.Fija);
        ajuste.VigenciaMeses.Should().Be(6);
    }

    [Fact]
    public void La_tolerancia_modificada_aplica_R6_sobre_el_tipo_del_requisito()
    {
        var conGrupo = Requisito(Tipo(grupo: GrupoTipoDocumento.RelacionLaboral));
        Modificacion(new ValoresModificadosRequisito(null, null, 10, null), conGrupo).ToleranciaDias.Should().Be(10);

        foreach (var grupo in new GrupoTipoDocumento?[] { GrupoTipoDocumento.FormacionPrl, GrupoTipoDocumento.VigilanciaDeLaSalud, null })
        {
            var sinTolerancia = Requisito(Tipo(grupo: grupo));
            FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(null, null, 10, null), sinTolerancia))
                .Should().Throw<InvalidOperationException>($"R-6 con el grupo {grupo}");
            Modificacion(new ValoresModificadosRequisito(null, null, 0, null), sinTolerancia).ToleranciaDias
                .Should().Be(0, "quitar la tolerancia siempre se puede");
        }
    }

    [Fact]
    public void La_tolerancia_modificada_va_de_0_al_maximo_y_no_con_un_requisito_sin_vencimiento()
    {
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(null, null, -1, null)))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(null, null, AtributosRequisito.ToleranciaMaximaDias + 1, null)))
            .Should().Throw<ArgumentOutOfRangeException>();

        var sinVencimiento = Requisito(modo: ModoVigenciaRequisito.SinVencimiento);
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(null, null, 5, null), sinVencimiento))
            .Should().Throw<ArgumentException>("el modo efectivo es el del requisito");
        FluentActions.Invoking(() => Modificacion(new ValoresModificadosRequisito(ModoVigenciaRequisito.SinVencimiento, null, 5, null)))
            .Should().Throw<ArgumentException>("ni con el modo que pone el ajuste");
        Modificacion(new ValoresModificadosRequisito(ModoVigenciaRequisito.LaPoneElDocumento, null, 5, null), sinVencimiento)
            .ToleranciaDias.Should().Be(5, "el ajuste le da vencimiento en este contrato");
    }

    [Fact]
    public void Una_modificacion_exige_el_tipo_del_requisito_y_un_requisito_activo()
    {
        var (requisito, _) = Requisito();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Modificar(Contrato, requisito, Tipo(), SoloBloqueo, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();

        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var tipo = Tipo();
        var retirado = plantilla.AnadirRequisito(tipo, null, Basicos);
        plantilla.RetirarRequisito(retirado.Id);
        FluentActions.Invoking(() => AjusteRequisitoContrato.Modificar(Contrato, retirado, tipo, SoloBloqueo, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<InvalidOperationException>();
    }

    // ---- Ajuste de inclusión ----

    [Theory]
    [InlineData(AmbitoAplicacion.Empresa, EntidadRequisito.Empresa)]
    [InlineData(AmbitoAplicacion.Trabajador, EntidadRequisito.Trabajador)]
    [InlineData(AmbitoAplicacion.Vehiculo, EntidadRequisito.VehiculoOMaquina)]
    public void Una_inclusion_es_N3_y_su_sujeto_sale_del_tipo(AmbitoAplicacion ambito, EntidadRequisito esperada)
    {
        var tipo = Tipo(ambito);

        var ajuste = AjusteRequisitoContrato.Incluir(Contrato, tipo, Inclusion, "Exigencia del Cliente empresarial", Autor, Hoy, null, Hoy);

        ajuste.Clase.Should().Be(ClaseAjusteRequisito.Incluir);
        ajuste.NivelOrigenRequisito.Should().Be(NivelExigencia.N3, "PB-6: nunca obligación legal");
        ajuste.Entidad.Should().Be(esperada);
        ajuste.TipoDocumentoId.Should().Be(tipo.Id);
        ajuste.RequisitoId.Should().BeNull();
        ajuste.ModoVigencia.Should().Be(ModoVigenciaRequisito.Fija);
        ajuste.VigenciaMeses.Should().Be(12);
        ajuste.BloqueaAcceso.Should().BeTrue();
        ajuste.TiposContratacion.Should().Be(TiposContratacion.Todos);
        ajuste.BloqueaPago.Should().BeTrue();
        ajuste.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.EspecificoTce);
        ajuste.Criterio.Should().BeNull();
    }

    [Theory]
    [InlineData(false, AmbitoDocumentoRequisito.GeneralTec)]
    [InlineData(true, AmbitoDocumentoRequisito.EspecificoTce)]
    [InlineData(false, AmbitoDocumentoRequisito.EspecificoCentro)]
    public void Una_inclusion_lleva_bloqueo_de_pago_ambito_y_criterio_como_un_requisito_de_plantilla(
        bool bloqueaPago, AmbitoDocumentoRequisito ambito)
    {
        var ajuste = AjusteRequisitoContrato.Incluir(
            Contrato, Tipo(), Inclusion with { BloqueaPago = bloqueaPago, AmbitoDocumento = ambito, Criterio = "  Firmado por el Trabajador.  " },
            "Motivo", Autor, Hoy, null, Hoy);

        ajuste.BloqueaPago.Should().Be(bloqueaPago);
        ajuste.AmbitoDocumento.Should().Be(ambito);
        ajuste.Criterio.Should().Be("Firmado por el Trabajador.", "como en RequisitoPlantilla, sin espacios sobrantes");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void El_criterio_en_blanco_de_una_inclusion_es_nulo(string criterio)
    {
        AjusteRequisitoContrato.Incluir(Contrato, Tipo(), Inclusion with { Criterio = criterio }, "Motivo", Autor, Hoy, null, Hoy)
            .Criterio.Should().BeNull();
    }

    [Fact]
    public void Una_inclusion_rechaza_un_criterio_demasiado_largo_y_un_ambito_desconocido()
    {
        var largo = new string('x', AtributosRequisito.LongitudMaximaCriterio + 1);
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(Contrato, Tipo(), Inclusion with { Criterio = largo }, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
        AjusteRequisitoContrato.Incluir(
                Contrato, Tipo(), Inclusion with { Criterio = new string('x', AtributosRequisito.LongitudMaximaCriterio) }, "Motivo", Autor, Hoy, null, Hoy)
            .Criterio.Should().HaveLength(AtributosRequisito.LongitudMaximaCriterio);

        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(
                Contrato, Tipo(), Inclusion with { AmbitoDocumento = (AmbitoDocumentoRequisito)0 }, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(
                Contrato, Tipo(), Inclusion with { AmbitoDocumento = (AmbitoDocumentoRequisito)99 }, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Una_modificacion_no_lleva_bloqueo_de_pago_ambito_ni_criterio()
    {
        var requisito = Requisito();
        var ajuste = Modificacion(new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 5, true), requisito, desde: Manana);

        ajuste.BloqueaPago.Should().BeNull();
        ajuste.AmbitoDocumento.Should().BeNull();
        ajuste.Criterio.Should().BeNull();

        ajuste.EditarModificacion(requisito.Requisito, requisito.Tipo, SoloBloqueo, "Otro motivo", Manana, null, Hoy);

        ajuste.BloqueaPago.Should().BeNull("editar una modificación tampoco los informa");
        ajuste.AmbitoDocumento.Should().BeNull();
        ajuste.Criterio.Should().BeNull();
    }

    [Fact]
    public void Una_inclusion_no_pide_un_tipo_archivado_ni_de_otro_ambito()
    {
        var archivado = Tipo();
        archivado.Archivar(null);
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(Contrato, archivado, Inclusion, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(Contrato, Tipo(AmbitoAplicacion.Proyecto), Inclusion, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void La_mascara_de_contratacion_solo_acota_a_Trabajadores()
    {
        var soloAutonomos = Inclusion with { TiposContratacion = TiposContratacion.Autonomo };

        AjusteRequisitoContrato.Incluir(Contrato, Tipo(AmbitoAplicacion.Trabajador), soloAutonomos, "Motivo", Autor, Hoy, null, Hoy)
            .TiposContratacion.Should().Be(TiposContratacion.Autonomo);
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(Contrato, Tipo(AmbitoAplicacion.Empresa), soloAutonomos, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(
                Contrato, Tipo(), Inclusion with { TiposContratacion = TiposContratacion.Ninguno }, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void La_tolerancia_de_una_inclusion_aplica_R6_y_0_es_sin_tolerancia()
    {
        AjusteRequisitoContrato.Incluir(Contrato, Tipo(), Inclusion with { ToleranciaDias = 0 }, "Motivo", Autor, Hoy, null, Hoy)
            .ToleranciaDias.Should().BeNull();
        AjusteRequisitoContrato.Incluir(Contrato, Tipo(), Inclusion with { ToleranciaDias = 7 }, "Motivo", Autor, Hoy, null, Hoy)
            .ToleranciaDias.Should().Be(7);
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(
                Contrato, Tipo(grupo: GrupoTipoDocumento.SegurosYMutua), Inclusion with { ToleranciaDias = 7 }, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(Contrato, Tipo(),
                Inclusion with { ModoVigencia = ModoVigenciaRequisito.SinVencimiento, VigenciaMeses = null, ToleranciaDias = 7 },
                "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(Contrato, Tipo(), Inclusion with { VigenciaMeses = null }, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
    }

    // ---- Comunes: motivo, autor y vigencia ----

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void El_motivo_es_obligatorio(string motivo)
    {
        FluentActions.Invoking(() => Modificacion(SoloBloqueo, motivo: motivo)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Modificacion(SoloBloqueo, motivo: new string('x', AjusteRequisitoContrato.LongitudMaximaMotivo + 1)))
            .Should().Throw<ArgumentException>();
        Modificacion(SoloBloqueo, motivo: "  Motivo con espacios  ").Motivo.Should().Be("Motivo con espacios");
    }

    [Fact]
    public void Falta_el_contrato_o_el_autor()
    {
        var (requisito, tipo) = Requisito();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Modificar(Guid.Empty, requisito, tipo, SoloBloqueo, "Motivo", Autor, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Incluir(Contrato, tipo, Inclusion, "Motivo", Guid.Empty, Hoy, null, Hoy))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void La_vigencia_no_acaba_antes_de_empezar_ni_antes_de_hoy()
    {
        var (requisito, tipo) = Requisito();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Modificar(Contrato, requisito, tipo, SoloBloqueo, "Motivo", Autor, Hoy.AddDays(5), Hoy.AddDays(4), Hoy))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => AjusteRequisitoContrato.Modificar(Contrato, requisito, tipo, SoloBloqueo, "Motivo", Autor, Hoy.AddDays(-5), Hoy.AddDays(-1), Hoy))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Retirar_es_acabar_hoy_y_un_vencido_no_se_edita()
    {
        var ajuste = Modificacion(SoloBloqueo);

        ajuste.Retirar(Hoy);

        ajuste.VigenteHasta.Should().Be(Hoy);
        ajuste.EstaVigente(Hoy).Should().BeTrue("el fin es inclusivo");
        ajuste.EstaVigente(Hoy.AddDays(1)).Should().BeFalse();
        FluentActions.Invoking(() => ajuste.Retirar(Hoy.AddDays(1))).Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(" ", 30, "motivo")]
    [InlineData("Otro motivo", 1, "vigenteHasta")]
    public void Editar_una_modificacion_con_motivo_o_vigencia_invalidos_no_cambia_nada(string motivo, int diasHasta, string parametro)
    {
        var requisito = Requisito();
        var ajuste = Modificacion(SoloBloqueo, requisito, desde: Manana);
        var antes = JsonSerializer.Serialize(ajuste);
        var valores = new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, 3, true);

        FluentActions.Invoking(() => ajuste.EditarModificacion(requisito.Requisito, requisito.Tipo, valores,
                motivo, Hoy.AddDays(2), Hoy.AddDays(diasHasta), Hoy))
            .Should().Throw<ArgumentException>().WithParameterName(parametro);

        JsonSerializer.Serialize(ajuste).Should().Be(antes);
    }

    [Theory]
    [InlineData(" ", 30, "motivo")]
    [InlineData("Otro motivo", 1, "vigenteHasta")]
    public void Editar_una_inclusion_con_motivo_o_vigencia_invalidos_no_cambia_nada(string motivo, int diasHasta, string parametro)
    {
        var tipo = Tipo();
        var ajuste = AjusteRequisitoContrato.Incluir(Contrato, tipo, Inclusion, "Motivo", Autor, Manana, null, Hoy);
        var antes = JsonSerializer.Serialize(ajuste);
        var cambios = Inclusion with
        {
            ModoVigencia = ModoVigenciaRequisito.LaPoneElDocumento,
            VigenciaMeses = null,
            ToleranciaDias = 3,
            BloqueaAcceso = false,
            BloqueaPago = false,
            TiposContratacion = TiposContratacion.Autonomo,
            Criterio = "Con sello del Centro",
            AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro,
        };

        FluentActions.Invoking(() => ajuste.EditarInclusion(tipo, cambios, motivo, Hoy.AddDays(2), Hoy.AddDays(diasHasta), Hoy))
            .Should().Throw<ArgumentException>().WithParameterName(parametro);

        JsonSerializer.Serialize(ajuste).Should().Be(antes);
    }

    [Fact]
    public void Editar_cambia_valores_pero_no_el_requisito_ni_la_clase()
    {
        var requisito = Requisito();
        var ajuste = Modificacion(SoloBloqueo, requisito, desde: Manana);

        ajuste.EditarModificacion(requisito.Requisito, requisito.Tipo, new ValoresModificadosRequisito(null, null, 3, null),
            "Otro motivo", Hoy.AddDays(2), Hoy.AddDays(30), Hoy);

        ajuste.ToleranciaDias.Should().Be(3);
        ajuste.BloqueaAcceso.Should().BeNull();
        ajuste.Motivo.Should().Be("Otro motivo");
        ajuste.VigenteDesde.Should().Be(Hoy.AddDays(2));
        ajuste.VigenteHasta.Should().Be(Hoy.AddDays(30));

        var otro = Requisito();
        FluentActions.Invoking(() => ajuste.EditarModificacion(otro.Requisito, otro.Tipo, SoloBloqueo, "Motivo", Manana, null, Hoy))
            .Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ajuste.EditarInclusion(Tipo(), Inclusion, "Motivo", Manana, null, Hoy))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Editar_una_inclusion_no_cambia_su_tipo()
    {
        var tipo = Tipo();
        var ajuste = AjusteRequisitoContrato.Incluir(Contrato, tipo, Inclusion, "Motivo", Autor, Manana, null, Hoy);

        ajuste.EditarInclusion(
            tipo,
            Inclusion with
            {
                BloqueaAcceso = false,
                BloqueaPago = false,
                AmbitoDocumento = AmbitoDocumentoRequisito.EspecificoCentro,
                Criterio = "Con sello del Centro",
            },
            "Motivo", Manana, null, Hoy);

        ajuste.BloqueaAcceso.Should().BeFalse();
        ajuste.BloqueaPago.Should().BeFalse();
        ajuste.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.EspecificoCentro);
        ajuste.Criterio.Should().Be("Con sello del Centro");

        ajuste.EditarInclusion(tipo, Inclusion with { Criterio = " " }, "Motivo", Manana, null, Hoy);
        ajuste.Criterio.Should().BeNull("quitar el criterio al editar lo deja nulo");
        FluentActions.Invoking(() => ajuste.EditarInclusion(Tipo(), Inclusion, "Motivo", Manana, null, Hoy))
            .Should().Throw<ArgumentException>();
    }
}
