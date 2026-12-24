using System.Text.Json;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Requisitos;

/// <summary>
/// Ola 1 de requisitos Inbound: nivel de origen y base normativa (IN-05), efecto combinable (IN-06), «No aplica» nunca en N1
/// con motivo, autorizador, respaldo y vigencia coherente (B-16, Q-9, D-23) y equivalencias entre documentos (IN-07). Los
/// tipos de documento y requisitos de base son inventados.
/// </summary>
public class RequisitosOla1Tests
{
    private static readonly DateOnly Hoy = new(2026, 11, 24);

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private static TipoDocumento Tipo(AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador) =>
        new("Tipo de prueba", null, false, 0, ambito, sensibilidad: SensibilidadDocumental.DatosPersonales);

    private static RequisitoBase Base(NivelExigencia nivel) => new($"base-{nivel}".ToLowerInvariant(), "Requisito de base", "Fundamento", nivel);

    private static RequisitoPlantilla Requisito(
        OrigenRequisito origen = OrigenRequisito.PropioTenant, NivelExigencia? nivelBase = null, AmbitoAplicacion ambito = AmbitoAplicacion.Trabajador) =>
        PlantillaRequisitos.ParaCentro(Guid.NewGuid())
            .AnadirRequisito(Tipo(ambito), nivelBase is { } nivel ? Base(nivel) : null, Basicos with { Origen = origen });

    private static ExcepcionRequisito NoAplica(
        RequisitoPlantilla requisito, string motivo = "Trabajo puntual sin exposición", DateOnly? hasta = null, Guid? respaldo = null) =>
        ExcepcionRequisito.Marcar(Guid.NewGuid(), requisito, null, motivo, "Ana Ruiz", "Directora de PRL",
            respaldo ?? Guid.NewGuid(), Guid.NewGuid(), Hoy, hasta, Hoy);

    [Theory]
    [InlineData(OrigenRequisito.PropioTenant, null, NivelExigencia.N3)]
    [InlineData(OrigenRequisito.ExigenciaN3, null, NivelExigencia.N3)]
    [InlineData(OrigenRequisito.Actividad, NivelExigencia.N3, NivelExigencia.N3)]
    [InlineData(OrigenRequisito.Actividad, NivelExigencia.N2, NivelExigencia.N2)]
    [InlineData(OrigenRequisito.Actividad, NivelExigencia.N1, NivelExigencia.N1)]
    [InlineData(OrigenRequisito.Convenio, NivelExigencia.N2, NivelExigencia.N2)]
    [InlineData(OrigenRequisito.Convenio, NivelExigencia.N1, NivelExigencia.N1)]
    [InlineData(OrigenRequisito.LegalN1, NivelExigencia.N1, NivelExigencia.N1)]
    public void El_nivel_de_origen_es_el_mas_exigente_del_origen_y_de_la_base(
        OrigenRequisito origen, NivelExigencia? nivelBase, NivelExigencia esperado)
    {
        Requisito(origen, nivelBase).NivelOrigen.Should().Be(esperado);
    }

    [Fact]
    public void Editar_el_origen_recalcula_el_nivel()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var tipo = Tipo();
        var baseN2 = Base(NivelExigencia.N2);
        var requisito = plantilla.AnadirRequisito(tipo, baseN2, Basicos with { Origen = OrigenRequisito.Convenio });

        plantilla.EditarRequisito(requisito.Id, tipo, baseN2, Basicos with { Origen = OrigenRequisito.Actividad });

        requisito.NivelOrigen.Should().Be(NivelExigencia.N2, "rotularlo de Actividad no le quita el nivel de su base");
    }

    [Fact]
    public void La_base_normativa_se_limpia_y_la_referencia_exige_la_cita()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());

        var requisito = plantilla.AnadirRequisito(Tipo(), null,
            Basicos with { BaseNormativa = "  RD 171/2004, art. 4  ", ReferenciaNormativa = " BOE-A-2004-1848 " });

        requisito.BaseNormativa.Should().Be("RD 171/2004, art. 4");
        requisito.ReferenciaNormativa.Should().Be("BOE-A-2004-1848");
        FluentActions.Invoking(() => plantilla.AnadirRequisito(Tipo(), null, Basicos with { ReferenciaNormativa = "BOE-A-2004-1848" }))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void La_base_y_la_referencia_normativas_admiten_sus_maximos_pero_no_un_caracter_mas()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var cita = new string('b', AtributosRequisito.LongitudMaximaBaseNormativa);
        var referencia = new string('r', AtributosRequisito.LongitudMaximaReferenciaNormativa);
        var atributos = Basicos with { BaseNormativa = cita, ReferenciaNormativa = referencia };

        var requisito = plantilla.AnadirRequisito(Tipo(), null, atributos);

        requisito.BaseNormativa.Should().Be(cita);
        requisito.ReferenciaNormativa.Should().Be(referencia);
        FluentActions.Invoking(() => plantilla.AnadirRequisito(Tipo(), null, atributos with { BaseNormativa = cita + "x" }))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(atributos.BaseNormativa));
        FluentActions.Invoking(() => plantilla.AnadirRequisito(Tipo(), null, atributos with { ReferenciaNormativa = referencia + "x" }))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(atributos.ReferenciaNormativa));
    }

    [Theory]
    [InlineData(false, false, EfectoRequisito.SoloAviso)]
    [InlineData(true, false, EfectoRequisito.BloqueaAcceso)]
    [InlineData(false, true, EfectoRequisito.BloqueaPago)]
    [InlineData(true, true, EfectoRequisito.BloqueaAcceso | EfectoRequisito.BloqueaPago)]
    public void El_efecto_combina_los_bloqueos_y_sin_ninguno_solo_avisa(bool acceso, bool pago, EfectoRequisito esperado)
    {
        var requisito = PlantillaRequisitos.ParaCentro(Guid.NewGuid())
            .AnadirRequisito(Tipo(), null, Basicos with { BloqueaAcceso = acceso, BloqueaPago = pago });

        requisito.Efecto.Should().Be(esperado);
    }

    [Theory]
    [InlineData(OrigenRequisito.LegalN1, NivelExigencia.N1)]
    [InlineData(OrigenRequisito.Actividad, NivelExigencia.N1)]
    public void No_aplica_nunca_sobre_un_requisito_N1(OrigenRequisito origen, NivelExigencia nivelBase)
    {
        FluentActions.Invoking(() => NoAplica(Requisito(origen, nivelBase)))
            .Should().Throw<InvalidOperationException>().WithMessage("*N1*");
    }

    [Theory]
    [InlineData(OrigenRequisito.Convenio, NivelExigencia.N2)]
    [InlineData(OrigenRequisito.ExigenciaN3, null)]
    public void No_aplica_sobre_N2_o_N3_copia_el_nivel_y_guarda_lo_autorizado(OrigenRequisito origen, NivelExigencia? nivelBase)
    {
        var requisito = Requisito(origen, nivelBase);
        var respaldo = Guid.NewGuid();

        var excepcion = NoAplica(requisito, motivo: "  Visita sin trabajos  ", respaldo: respaldo);

        excepcion.NivelOrigenRequisito.Should().Be(requisito.NivelOrigen);
        excepcion.RequisitoId.Should().Be(requisito.Id);
        excepcion.Motivo.Should().Be("Visita sin trabajos");
        excepcion.AutorizadoPorCargo.Should().Be("Directora de PRL");
        excepcion.DocumentoRespaldoId.Should().Be(respaldo);
        excepcion.VigenteHasta.Should().BeNull("sin fecha de fin es permanente");
        excepcion.EstaVigente(Hoy.AddYears(5)).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void No_aplica_exige_motivo(string? motivo)
    {
        FluentActions.Invoking(() => NoAplica(Requisito(), motivo: motivo!)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void No_aplica_exige_quien_autoriza_su_cargo_y_el_respaldo()
    {
        var requisito = Requisito();

        FluentActions.Invoking(() => ExcepcionRequisito.Marcar(Guid.NewGuid(), requisito, null, "Motivo", " ", "Cargo",
            Guid.NewGuid(), Guid.NewGuid(), Hoy, null, Hoy)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => ExcepcionRequisito.Marcar(Guid.NewGuid(), requisito, null, "Motivo", "Ana Ruiz", "",
            Guid.NewGuid(), Guid.NewGuid(), Hoy, null, Hoy)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => NoAplica(requisito, respaldo: Guid.Empty))
            .Should().Throw<ArgumentException>().WithMessage("*respaldo*");
    }

    [Fact]
    public void No_aplica_rechaza_identificadores_vacios_de_contrato_usuario_y_sujeto()
    {
        var requisito = Requisito();
        ExcepcionRequisito Marcar(Guid contrato, Guid usuario, Guid? sujeto = null) =>
            ExcepcionRequisito.Marcar(contrato, requisito, sujeto, "Motivo", "Ana Ruiz", "Cargo",
                Guid.NewGuid(), usuario, Hoy, null, Hoy);

        FluentActions.Invoking(() => Marcar(Guid.Empty, Guid.NewGuid()))
            .Should().Throw<ArgumentException>().WithParameterName("contratoAccesoId");
        FluentActions.Invoking(() => Marcar(Guid.NewGuid(), Guid.Empty))
            .Should().Throw<ArgumentException>().WithParameterName("marcadoPorUsuarioId");
        FluentActions.Invoking(() => Marcar(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty))
            .Should().Throw<ArgumentException>().WithParameterName("sujetoId");
    }

    [Fact]
    public void No_aplica_admite_el_maximo_de_cada_texto_recortado_y_rechaza_un_caracter_mas()
    {
        var requisito = Requisito();
        var motivo = new string('m', ExcepcionRequisito.LongitudMaximaMotivo);
        var nombre = new string('n', ExcepcionRequisito.LongitudMaximaAutorizador);
        var cargo = new string('c', ExcepcionRequisito.LongitudMaximaAutorizador);
        ExcepcionRequisito Marcar(string razon, string quien, string puesto) =>
            ExcepcionRequisito.Marcar(Guid.NewGuid(), requisito, null, razon, quien, puesto, Guid.NewGuid(), Guid.NewGuid(), Hoy, null, Hoy);

        var excepcion = Marcar($" {motivo} ", $" {nombre} ", $" {cargo} ");

        excepcion.Motivo.Should().Be(motivo);
        excepcion.AutorizadoPorNombre.Should().Be(nombre);
        excepcion.AutorizadoPorCargo.Should().Be(cargo);
        FluentActions.Invoking(() => Marcar(motivo + "x", nombre, cargo))
            .Should().Throw<ArgumentException>().WithParameterName("motivo");
        FluentActions.Invoking(() => Marcar(motivo, nombre + "x", cargo))
            .Should().Throw<ArgumentException>().WithParameterName("autorizadoPorNombre");
        FluentActions.Invoking(() => Marcar(motivo, nombre, cargo + "x"))
            .Should().Throw<ArgumentException>().WithParameterName("autorizadoPorCargo");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void Q11_no_aplica_solo_se_marca_desde_hoy_aunque_el_fin_sea_compatible(int dias)
    {
        FluentActions.Invoking(() => ExcepcionRequisito.Marcar(Guid.NewGuid(), Requisito(), null, "Motivo", "Ana Ruiz", "Cargo",
                Guid.NewGuid(), Guid.NewGuid(), Hoy.AddDays(dias), Hoy.AddDays(2), Hoy))
            .Should().Throw<ArgumentException>().WithParameterName("desde");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void Q11_editar_no_permite_desplazar_el_inicio_ni_cambia_los_demas_datos(int dias)
    {
        var excepcion = NoAplica(Requisito());
        var antes = JsonSerializer.Serialize(excepcion);

        FluentActions.Invoking(() => excepcion.Editar("Otro motivo", "Eva Gil", "Otro cargo", Guid.NewGuid(),
                Hoy.AddDays(dias), Hoy.AddDays(5), Hoy.AddDays(1)))
            .Should().Throw<ArgumentException>().WithParameterName("vigenteDesde");

        JsonSerializer.Serialize(excepcion).Should().Be(antes);
    }

    [Fact]
    public void Q11_editar_al_dia_siguiente_conserva_el_inicio_y_el_ultimo_dia_es_inclusivo()
    {
        var excepcion = NoAplica(Requisito());
        var manana = Hoy.AddDays(1);

        excepcion.Editar("Otro motivo", "Ana Ruiz", "Cargo", Guid.NewGuid(), Hoy, manana, manana);

        excepcion.Motivo.Should().Be("Otro motivo");
        excepcion.VigenteDesde.Should().Be(Hoy);
        excepcion.EstaVigente(manana).Should().BeTrue();
        excepcion.EstaVigente(manana.AddDays(1)).Should().BeFalse();
    }

    [Fact]
    public void La_vigencia_no_acaba_antes_de_empezar_ni_antes_de_hoy()
    {
        var requisito = Requisito();

        FluentActions.Invoking(() => NoAplica(requisito, hasta: Hoy.AddDays(-1)))
            .Should().Throw<ArgumentException>().WithParameterName("vigenteHasta");

        var temporal = NoAplica(requisito, hasta: Hoy.AddDays(30));
        FluentActions.Invoking(() => temporal.Editar("Otro motivo", "Ana Ruiz", "Cargo", Guid.NewGuid(), Hoy, Hoy, Hoy.AddDays(1)))
            .Should().Throw<ArgumentException>().WithParameterName("vigenteHasta");
        temporal.EstaVigente(Hoy.AddDays(30)).Should().BeTrue();
        temporal.EstaVigente(Hoy.AddDays(31)).Should().BeFalse();
        temporal.EstaVigente(Hoy.AddDays(-1)).Should().BeFalse();
    }

    [Fact]
    public void Retirar_es_editar_con_fin_hoy_y_lo_vencido_no_se_edita()
    {
        var excepcion = NoAplica(Requisito());

        excepcion.Editar(excepcion.Motivo, excepcion.AutorizadoPorNombre, excepcion.AutorizadoPorCargo,
            excepcion.DocumentoRespaldoId, excepcion.VigenteDesde, Hoy, Hoy);

        excepcion.VigenteHasta.Should().Be(Hoy);
        excepcion.EstaVigente(Hoy.AddDays(1)).Should().BeFalse();
        FluentActions.Invoking(() => excepcion.Editar("Otro", "Ana Ruiz", "Cargo", Guid.NewGuid(), Hoy, null, Hoy.AddDays(1)))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void No_aplica_rechaza_un_requisito_retirado_y_un_sujeto_en_un_requisito_de_Empresa()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var retirado = plantilla.AnadirRequisito(Tipo(), null, Basicos);
        plantilla.RetirarRequisito(retirado.Id);
        var deEmpresa = Requisito(ambito: AmbitoAplicacion.Empresa);

        FluentActions.Invoking(() => NoAplica(retirado)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => ExcepcionRequisito.Marcar(Guid.NewGuid(), deEmpresa, Guid.NewGuid(), "Motivo", "Ana Ruiz",
            "Cargo", Guid.NewGuid(), Guid.NewGuid(), Hoy, null, Hoy)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Una_equivalencia_cubre_un_requisito_del_mismo_sujeto_con_otro_tipo()
    {
        var requisito = Requisito();
        var certificado = Tipo();

        var equivalencia = EquivalenciaDocumental.Crear(certificado, requisito);

        equivalencia.Should().Match<EquivalenciaDocumental>(e => e.TipoDocumentoId == certificado.Id && e.RequisitoId == requisito.Id && e.Activa);
        FluentActions.Invoking(() => EquivalenciaDocumental.Crear(Tipo(AmbitoAplicacion.Empresa), requisito))
            .Should().Throw<ArgumentException>();
        equivalencia.Retirar();
        equivalencia.Activa.Should().BeFalse();
    }

    [Theory]
    [InlineData(OrigenRequisito.LegalN1, NivelExigencia.N1)]
    [InlineData(OrigenRequisito.Actividad, NivelExigencia.N1)]
    [InlineData(OrigenRequisito.Convenio, NivelExigencia.N1)]
    public void Una_equivalencia_no_recae_en_un_requisito_de_nivel_N1_sea_cual_sea_su_origen(OrigenRequisito origen, NivelExigencia nivelBase)
    {
        var n1 = Requisito(origen, nivelBase);
        n1.NivelOrigen.Should().Be(NivelExigencia.N1, "control: el requisito es N1");

        EquivalenciaDocumental.AdmiteEquivalencias(n1).Should().BeFalse();
        FluentActions.Invoking(() => EquivalenciaDocumental.Crear(Tipo(), n1))
            .Should().Throw<InvalidOperationException>().WithMessage("*N1*");
    }

    [Theory]
    [InlineData(OrigenRequisito.PropioTenant, null, NivelExigencia.N3)]
    [InlineData(OrigenRequisito.ExigenciaN3, null, NivelExigencia.N3)]
    [InlineData(OrigenRequisito.Convenio, NivelExigencia.N2, NivelExigencia.N2)]
    [InlineData(OrigenRequisito.Actividad, NivelExigencia.N2, NivelExigencia.N2)]
    public void Una_equivalencia_si_recae_en_un_requisito_de_nivel_N2_o_N3(
        OrigenRequisito origen, NivelExigencia? nivelBase, NivelExigencia nivelEsperado)
    {
        var requisito = Requisito(origen, nivelBase);
        requisito.NivelOrigen.Should().Be(nivelEsperado, "control: el nivel que se prueba");

        EquivalenciaDocumental.AdmiteEquivalencias(requisito).Should().BeTrue();
        var certificado = Tipo();
        EquivalenciaDocumental.Crear(certificado, requisito).Should()
            .Match<EquivalenciaDocumental>(e => e.TipoDocumentoId == certificado.Id && e.RequisitoId == requisito.Id && e.Activa);
    }

    [Fact]
    public void El_tipo_del_propio_requisito_no_es_una_equivalencia()
    {
        var plantilla = PlantillaRequisitos.ParaCentro(Guid.NewGuid());
        var tipo = Tipo();
        var requisito = plantilla.AnadirRequisito(tipo, null, Basicos);

        FluentActions.Invoking(() => EquivalenciaDocumental.Crear(tipo, requisito)).Should().Throw<ArgumentException>();
    }

    /// <summary>En el alta basta con motivo y quién autoriza (Chris, 2026-12-24). El respaldo se completa después y ya no se quita.</summary>
    [Fact]
    public void Lo_decidido_en_el_alta_no_pide_respaldo_pero_nunca_alcanza_a_lo_legal_ni_pierde_el_que_tenga()
    {
        static ExcepcionRequisito EnElAlta(RequisitoPlantilla requisito, string motivo = "Motivo", string autoriza = "Ana Ruiz") =>
            ExcepcionRequisito.MarcarEnElAlta(Guid.NewGuid(), requisito, motivo, autoriza, Guid.NewGuid(), null, Hoy);

        var excepcion = EnElAlta(Requisito());
        excepcion.AutorizadoPorCargo.Should().BeNull();
        excepcion.DocumentoRespaldoId.Should().BeNull();
        excepcion.VigenteDesde.Should().Be(Hoy);

        FluentActions.Invoking(() => EnElAlta(Requisito(), motivo: " ")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => EnElAlta(Requisito(), autoriza: "")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => EnElAlta(Requisito(OrigenRequisito.Actividad, NivelExigencia.N1))).Should().Throw<InvalidOperationException>();

        excepcion.Editar("Otro motivo", "Ana Ruiz", null, null, Hoy, null, Hoy);
        FluentActions.Invoking(() => excepcion.Editar("Motivo", "Ana Ruiz", "Directora", null, Hoy, null, Hoy)).Should().Throw<ArgumentException>();
        excepcion.Editar("Motivo", "Ana Ruiz", "Directora", Guid.NewGuid(), Hoy, null, Hoy);
        FluentActions.Invoking(() => excepcion.Editar("Motivo", "Ana Ruiz", null, null, Hoy, null, Hoy)).Should().Throw<ArgumentException>();
    }
}
