using CaeManager.Domain.Inbound.PendientesValidacion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.PendientesValidacion;

public class PendienteValidacionInboundTests
{
    private static readonly DateTime Ahora = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
    private static readonly PendienteValidacionInbound.Procedencia Origen = new(Guid.NewGuid(), Guid.NewGuid());

    private static PendienteValidacionInbound Nueva(Guid? trabajador = null, Guid? tipo = null) =>
        PendienteValidacionInbound.Indexar(Origen, trabajador, tipo, Ahora);

    [Fact]
    public void La_subida_es_independiente_del_procesamiento_y_nunca_posterior()
    {
        var subida = Ahora.AddDays(-3);
        var entrada = PendienteValidacionInbound.Indexar(Origen, null, null, Ahora, subida);
        entrada.SubidoEnUtc.Should().Be(subida);
        entrada.IndexadoEnUtc.Should().Be(Ahora);
        Nueva().SubidoEnUtc.Should().BeNull();
        foreach (var invalida in new[] { Ahora.AddSeconds(1), DateTime.SpecifyKind(subida, DateTimeKind.Unspecified) })
        {
            var indexar = () => PendienteValidacionInbound.Indexar(Origen, null, null, Ahora, invalida);
            indexar.Should().Throw<ArgumentException>();
        }
    }

    [Fact]
    public void Indexar_conserva_la_procedencia_el_sujeto_y_el_tipo_y_nace_pendiente()
    {
        var trabajador = Guid.NewGuid();
        var tipo = Guid.NewGuid();

        var entrada = Nueva(trabajador, tipo);

        // Mata: cruzar o no copiar cualquiera de las coordenadas, o nacer en otro estado.
        entrada.ContratoAccesoId.Should().Be(Origen.ContratoAccesoId);
        entrada.DocumentoOrigenId.Should().Be(Origen.DocumentoOrigenId);
        entrada.TrabajadorOrigenId.Should().Be(trabajador);
        entrada.TipoDocumentoId.Should().Be(tipo);
        entrada.IndexadoEnUtc.Should().Be(Ahora);
        entrada.Estado.Should().Be(EstadoPendienteValidacionInbound.PendienteDeVeredicto);
        entrada.EstaPendiente.Should().BeTrue();
        entrada.ResueltoEnUtc.Should().BeNull();
        entrada.Id.Version.Should().Be(7, "los ids se generan en la aplicación como UUID v7");
    }

    [Fact]
    public void Un_Documento_de_la_Empresa_contratista_va_sin_Trabajador_y_sin_correspondencia_va_sin_tipo()
    {
        var entrada = Nueva();

        entrada.TrabajadorOrigenId.Should().BeNull();
        entrada.TipoDocumentoId.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Indexar_exige_contrato_y_Documento(bool sinContrato)
    {
        var procedencia = sinContrato
            ? Origen with { ContratoAccesoId = Guid.Empty }
            : Origen with { DocumentoOrigenId = Guid.Empty };

        // Mata: quitar cualquiera de las dos guardas de ExigirId.
        var indexar = () => PendienteValidacionInbound.Indexar(procedencia, null, null, Ahora);

        indexar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Indexar_sin_procedencia_falla()
    {
        // Mata: quitar ArgumentNullException.ThrowIfNull (fallaría más tarde con NullReferenceException).
        var indexar = () => PendienteValidacionInbound.Indexar(null!, null, null, Ahora);

        indexar.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Un_sujeto_o_un_tipo_presentes_no_pueden_ser_el_id_vacio()
    {
        // Mata: quitar la guarda de Guid.Empty en el Trabajador o en el tipo (Guid.Empty no es «sin sujeto»).
        ((Action)(() => Nueva(trabajador: Guid.Empty))).Should().Throw<ArgumentException>();
        ((Action)(() => Nueva(tipo: Guid.Empty))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Los_instantes_son_UTC_y_no_el_valor_por_defecto()
    {
        // Mata: quitar ExigirUtc de Indexar o de Resolver (Npgsql fallaría tarde, al guardar en timestamptz).
        var local = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Local);
        ((Action)(() => PendienteValidacionInbound.Indexar(Origen, null, null, local))).Should().Throw<ArgumentException>();
        ((Action)(() => PendienteValidacionInbound.Indexar(Origen, null, null, default))).Should().Throw<ArgumentException>();
        ((Action)(() => PendienteValidacionInbound.Indexar(Origen, null, null, DateTime.SpecifyKind(default, DateTimeKind.Utc))))
            .Should().Throw<ArgumentException>();
        ((Action)(() => Nueva().Retirar(DateTime.SpecifyKind(Ahora.AddHours(1), DateTimeKind.Unspecified))))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Mientras_esta_pendiente_el_tipo_puede_llegar_o_corregirse()
    {
        var entrada = Nueva();
        var tipo = Guid.NewGuid();
        var otro = Guid.NewGuid();

        entrada.CorresponderTipo(tipo);
        entrada.TipoDocumentoId.Should().Be(tipo);
        entrada.CorresponderTipo(otro);

        // Mata: que CorresponderTipo no escriba el tipo, o que acepte Guid.Empty como tipo.
        entrada.TipoDocumentoId.Should().Be(otro);
        ((Action)(() => entrada.CorresponderTipo(Guid.Empty))).Should().Throw<ArgumentException>();
        entrada.TipoDocumentoId.Should().Be(otro);
        entrada.EstaPendiente.Should().BeTrue();
    }

    [Fact]
    public void El_veredicto_saca_la_entrada_del_indice_con_su_momento()
    {
        var entrada = Nueva();

        entrada.ResolverConVeredicto(Ahora.AddHours(1));

        // Mata: resolver a otro estado o no escribir ResueltoEnUtc.
        entrada.Estado.Should().Be(EstadoPendienteValidacionInbound.ConVeredicto);
        entrada.EstaPendiente.Should().BeFalse();
        entrada.ResueltoEnUtc.Should().Be(Ahora.AddHours(1));
    }

    [Fact]
    public void La_retirada_saca_la_entrada_del_indice_con_su_momento()
    {
        var entrada = Nueva();

        entrada.Retirar(Ahora.AddHours(1));

        // Mata: que Retirar lleve a ConVeredicto (o al revés).
        entrada.Estado.Should().Be(EstadoPendienteValidacionInbound.Retirado);
        entrada.EstaPendiente.Should().BeFalse();
        entrada.ResueltoEnUtc.Should().Be(Ahora.AddHours(1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Una_entrada_resuelta_ya_no_cambia(bool primeroVeredicto)
    {
        var tipo = Guid.NewGuid();
        var entrada = Nueva(tipo: tipo);
        if (primeroVeredicto)
            entrada.ResolverConVeredicto(Ahora.AddHours(1));
        else
            entrada.Retirar(Ahora.AddHours(1));
        var estado = entrada.Estado;

        // Mata: quitar la guarda de EstaPendiente en Resolver o en CorresponderTipo (un veredicto podría «desretirar», pisar
        // el momento o cambiar el tipo de una entrada ya fuera del índice).
        ((Action)(() => entrada.ResolverConVeredicto(Ahora.AddHours(2)))).Should().Throw<InvalidOperationException>();
        ((Action)(() => entrada.Retirar(Ahora.AddHours(2)))).Should().Throw<InvalidOperationException>();
        ((Action)(() => entrada.CorresponderTipo(Guid.NewGuid()))).Should().Throw<InvalidOperationException>();
        entrada.Estado.Should().Be(estado);
        entrada.ResueltoEnUtc.Should().Be(Ahora.AddHours(1));
        entrada.TipoDocumentoId.Should().Be(tipo);
    }

    [Fact]
    public void No_sale_del_indice_antes_de_entrar_pero_si_en_el_mismo_instante()
    {
        // Mata: quitar la comparación con IndexadoEnUtc o cambiar < por <=.
        ((Action)(() => Nueva().Retirar(Ahora.AddTicks(-1)))).Should().Throw<ArgumentException>();
        var entrada = Nueva();
        entrada.ResolverConVeredicto(Ahora);
        entrada.ResueltoEnUtc.Should().Be(Ahora);
    }

    [Fact]
    public void El_estado_es_una_lista_cerrada_de_tres_valores()
    {
        // Mata: añadir un estado en el dominio sin tocar CK_PendientesValidacionInbound_Estado ni el disparador.
        Enum.GetNames<EstadoPendienteValidacionInbound>().Should().Equal(
            nameof(EstadoPendienteValidacionInbound.PendienteDeVeredicto),
            nameof(EstadoPendienteValidacionInbound.ConVeredicto),
            nameof(EstadoPendienteValidacionInbound.Retirado));
    }

    [Fact]
    public void La_entrada_solo_lleva_ids_instantes_y_estado()
    {
        // Mata: añadir a la entidad una propiedad de texto, de fecha del Documento, de archivo o un Tenant de origen copiado
        // (D-4: solo metadatos; el Tenant TEC sale del contrato).
        typeof(PendienteValidacionInbound).GetProperties()
            .Where(p => p.DeclaringType == typeof(PendienteValidacionInbound))
            .Select(p => p.Name)
            .Should().BeEquivalentTo(
                "ContratoAccesoId", "DocumentoOrigenId", "TrabajadorOrigenId", "TipoDocumentoId",
                "IndexadoEnUtc", "SubidoEnUtc", "Estado", "ResueltoEnUtc", "EstaPendiente");
    }
}
