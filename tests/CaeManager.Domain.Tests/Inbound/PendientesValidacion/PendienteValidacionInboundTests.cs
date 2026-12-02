using CaeManager.Domain.Inbound.PendientesValidacion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.PendientesValidacion;

public class PendienteValidacionInboundTests
{
    private static readonly DateTime Ahora = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Emision = new(2026, 11, 1);
    private static readonly PendienteValidacionInbound.Procedencia Origen = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    private static PendienteValidacionInbound Nueva(Guid? trabajador = null, Guid? tipo = null, DateOnly? vencimiento = null) =>
        PendienteValidacionInbound.Indexar(Origen, trabajador, tipo, Emision, vencimiento, Ahora);

    [Fact]
    public void Indexar_conserva_la_procedencia_el_sujeto_el_tipo_las_fechas_y_nace_pendiente()
    {
        var trabajador = Guid.NewGuid();
        var tipo = Guid.NewGuid();

        var entrada = Nueva(trabajador, tipo, Emision.AddYears(1));

        // Mata: cruzar o no copiar cualquiera de las coordenadas, o nacer en otro estado.
        (entrada.ContratoAccesoId, entrada.TenantOrigenId, entrada.DocumentoOrigenId)
            .Should().Be((Origen.ContratoAccesoId, Origen.TenantOrigenId, Origen.DocumentoOrigenId));
        (entrada.TrabajadorOrigenId, entrada.TipoDocumentoId).Should().Be((trabajador, tipo));
        (entrada.FechaEmision, entrada.FechaVencimiento).Should().Be((Emision, Emision.AddYears(1)));
        entrada.IndexadoEnUtc.Should().Be(Ahora);
        entrada.Estado.Should().Be(EstadoPendienteValidacionInbound.PendienteDeVeredicto);
        entrada.EstaPendiente.Should().BeTrue();
        entrada.ResueltoEnUtc.Should().BeNull();
    }

    [Fact]
    public void Un_Documento_de_la_Empresa_contratista_va_sin_Trabajador_y_sin_correspondencia_va_sin_tipo()
    {
        var entrada = Nueva();

        entrada.TrabajadorOrigenId.Should().BeNull();
        entrada.TipoDocumentoId.Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Indexar_exige_contrato_Tenant_de_origen_y_Documento(int vacio)
    {
        var procedencia = vacio switch
        {
            0 => Origen with { ContratoAccesoId = Guid.Empty },
            1 => Origen with { TenantOrigenId = Guid.Empty },
            _ => Origen with { DocumentoOrigenId = Guid.Empty },
        };

        // Mata: quitar cualquiera de las tres guardas de ExigirId.
        var indexar = () => PendienteValidacionInbound.Indexar(procedencia, null, null, Emision, null, Ahora);

        indexar.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Un_sujeto_o_un_tipo_presentes_no_pueden_ser_el_id_vacio()
    {
        // Mata: quitar la guarda de Guid.Empty en el Trabajador o en el tipo (Guid.Empty no es «sin sujeto»).
        ((Action)(() => Nueva(trabajador: Guid.Empty))).Should().Throw<ArgumentException>();
        ((Action)(() => Nueva(tipo: Guid.Empty))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void El_vencimiento_no_es_anterior_a_la_emision_pero_puede_coincidir()
    {
        // Mata: quitar la guarda o cambiar < por <=.
        ((Action)(() => Nueva(vencimiento: Emision.AddDays(-1)))).Should().Throw<ArgumentException>();
        Nueva(vencimiento: Emision).FechaVencimiento.Should().Be(Emision);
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
        entrada.ResueltoEnUtc.Should().Be(Ahora.AddHours(1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Una_entrada_resuelta_ya_no_cambia(bool primeroVeredicto)
    {
        var entrada = Nueva();
        if (primeroVeredicto)
            entrada.ResolverConVeredicto(Ahora.AddHours(1));
        else
            entrada.Retirar(Ahora.AddHours(1));
        var estado = entrada.Estado;

        // Mata: quitar la guarda de EstaPendiente (un veredicto podría «desretirar» o pisar el momento).
        ((Action)(() => entrada.ResolverConVeredicto(Ahora.AddHours(2)))).Should().Throw<InvalidOperationException>();
        ((Action)(() => entrada.Retirar(Ahora.AddHours(2)))).Should().Throw<InvalidOperationException>();
        entrada.Estado.Should().Be(estado);
        entrada.ResueltoEnUtc.Should().Be(Ahora.AddHours(1));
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
}
