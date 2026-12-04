using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// El plan de la siembra de volumen de Inbound (V10) es puro y determinista: estos tests fijan su reparto (7 Tenants TEC, 300
/// Centros con Empresas contratistas repetidas, unos mil documentos pendientes de validar y evidencias Aceptadas y Rechazadas),
/// sus variaciones de la lectura entre Tenants (un Tenant TEC con el consentimiento revocado y contratos sin Trabajadores
/// asignados), su coherencia interna (cada documento de Trabajador es de un asignado a su contrato) y que sus generadores
/// no repiten identidades. La escritura de las filas y la medida de la cola y del evaluador sobre ellas son del test de
/// integración <c>InboundVolumenRendimientoBajoRuntimeTests</c>.
/// </summary>
public class PerfilVolumenInboundTests
{
    [Fact]
    public void Hay_trescientos_Centros_y_dos_contratos_en_cada_uno_salvo_el_Centro_mayor_que_los_tiene_con_las_siete_Empresas()
    {
        var porCentro = PerfilVolumenInbound.Contratos.GroupBy(c => c.Centro).ToDictionary(g => g.Key, g => g.ToList());

        porCentro.Keys.Should().BeEquivalentTo(Enumerable.Range(0, PerfilVolumenInbound.Centros));
        porCentro[PerfilVolumenInbound.CentroMayor].Select(c => c.Tec).Should().BeEquivalentTo(Enumerable.Range(0, 7));
        foreach (var (centro, contratos) in porCentro.Where(p => p.Key != PerfilVolumenInbound.CentroMayor))
            contratos.Select(c => c.Tec).Distinct().Should().HaveCount(2, $"el Centro {centro} tiene dos Empresas contratistas distintas");
        PerfilVolumenInbound.Contratos.Should().HaveCount(299 * 2 + 7);
        PerfilVolumenInbound.Contratos.Select(c => c.Indice).Should().Equal(Enumerable.Range(0, PerfilVolumenInbound.Contratos.Count));
    }

    [Fact]
    public void Las_Empresas_contratistas_se_repiten_entre_Centros()
    {
        var centrosPorTec = PerfilVolumenInbound.Contratos
            .GroupBy(c => c.Tec)
            .ToDictionary(g => g.Key, g => g.Select(c => c.Centro).Distinct().Count());

        centrosPorTec.Keys.Should().BeEquivalentTo(Enumerable.Range(0, PerfilVolumenInbound.TenantsTec));
        centrosPorTec.Values.Should().OnlyContain(n => n >= 60, "cada Empresa contratista está en muchos Centros del grupo");
    }

    [Fact]
    public void La_cola_lista_unos_mil_documentos_pendientes_y_el_resto_queda_Aceptado_o_Rechazado()
    {
        var porVeredicto = PerfilVolumenInbound.Documentos.GroupBy(d => d.Veredicto).ToDictionary(g => g.Key, g => g.Count());

        PerfilVolumenInbound.PendientesEnLaCola.Should().BeInRange(900, 1_100);
        PerfilVolumenInbound.PendientesEnLaCola.Should().Be(
            PerfilVolumenInbound.Documentos.Count(d => d.Veredicto == PerfilVolumenInbound.Veredicto.Pendiente && d.Tec != PerfilVolumenInbound.TecConConsentimientoRevocado));
        porVeredicto[PerfilVolumenInbound.Veredicto.Aceptada].Should().BeGreaterThan(300);
        porVeredicto[PerfilVolumenInbound.Veredicto.Rechazada].Should().BeGreaterThan(50);
    }

    [Fact]
    public void Hay_un_Tenant_TEC_con_el_consentimiento_revocado_y_contratos_sin_Trabajadores_asignados()
    {
        // C1: un Tenant TEC deja de dar lectura, y tiene pendientes que la cola ya no lista.
        Enumerable.Range(0, PerfilVolumenInbound.TenantsTec).Count(t => !PerfilVolumenInbound.ConsentimientoVigente(t)).Should().Be(1);
        PerfilVolumenInbound.Documentos.Should().Contain(d =>
            d.Tec == PerfilVolumenInbound.TecConConsentimientoRevocado && d.Veredicto == PerfilVolumenInbound.Veredicto.Pendiente);
        PerfilVolumenInbound.ContratosLeidos.Should().BeLessThan(PerfilVolumenInbound.Contratos.Count);

        // C4: contratos leídos sin Trabajadores asignados, que solo dan a leer los documentos de la Empresa contratista.
        var sinAsignar = PerfilVolumenInbound.Contratos
            .Where(c => c.Trabajadores.Count == 0 && PerfilVolumenInbound.ConsentimientoVigente(c.Tec)).ToList();
        sinAsignar.Should().NotBeEmpty();
        PerfilVolumenInbound.Documentos.Where(d => sinAsignar.Any(c => c.Indice == d.Contrato))
            .Should().OnlyContain(d => d.Trabajador == null).And.Contain(d => PerfilVolumenInbound.EnLaCola(d));
        PerfilVolumenInbound.Asignaciones.Should().Be(PerfilVolumenInbound.Contratos.Sum(c => c.Trabajadores.Count));
    }

    [Fact]
    public void El_Centro_mayor_tiene_cientos_de_Trabajadores_con_evidencia_y_ningun_documento_pendiente()
    {
        var delMayor = PerfilVolumenInbound.Documentos.Where(d => PerfilVolumenInbound.Contratos[d.Contrato].Centro == PerfilVolumenInbound.CentroMayor).ToList();

        delMayor.Should().NotBeEmpty().And.OnlyContain(d => d.Veredicto != PerfilVolumenInbound.Veredicto.Pendiente);
        delMayor.Where(d => d.Trabajador != null).Select(d => (d.Tec, d.Trabajador)).Distinct().Should().HaveCount(7 * 40);

        var trabajadoresPorCentro = PerfilVolumenInbound.Contratos
            .GroupBy(c => c.Centro)
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Trabajadores.Count));
        trabajadoresPorCentro.OrderByDescending(p => p.Value).First().Key.Should().Be(PerfilVolumenInbound.CentroMayor);
        trabajadoresPorCentro.Where(p => p.Key != PerfilVolumenInbound.CentroMayor).Max(p => p.Value)
            .Should().BeLessThan(trabajadoresPorCentro[PerfilVolumenInbound.CentroMayor] / 10);
    }

    [Fact]
    public void Cada_documento_de_Trabajador_es_de_un_asignado_al_contrato_y_cada_contrato_lleva_los_de_la_Empresa()
    {
        foreach (var documento in PerfilVolumenInbound.Documentos)
        {
            var contrato = PerfilVolumenInbound.Contratos[documento.Contrato];
            documento.Tec.Should().Be(contrato.Tec);
            if (documento.Trabajador is { } trabajador)
            {
                contrato.Trabajadores.Should().Contain(trabajador);
                PerfilVolumenInbound.TiposDeTrabajador.Should().Contain(documento.Tipo);
            }
            else
            {
                PerfilVolumenInbound.TiposDeEmpresa.Should().Contain(documento.Tipo);
            }
        }

        // Los de la Empresa propia salen en todos los contratos del Tenant TEC, con o sin Trabajadores asignados.
        foreach (var contrato in PerfilVolumenInbound.Contratos)
            PerfilVolumenInbound.Documentos.Where(d => d.Contrato == contrato.Indice && d.Trabajador == null).Select(d => d.Tipo)
                .Should().BeEquivalentTo(PerfilVolumenInbound.TiposDeEmpresa, $"contrato {contrato.Indice}");

        PerfilVolumenInbound.Documentos.Select(d => (d.Contrato, d.Trabajador, d.Tipo)).Should().OnlyHaveUniqueItems();
        PerfilVolumenInbound.Contratos.Should().OnlyContain(c => c.Trabajadores.Distinct().Count() == c.Trabajadores.Count);
    }

    [Fact]
    public void El_plan_es_determinista_y_sus_generadores_no_repiten_identidades()
    {
        PerfilVolumenInbound.Contratos.Should().BeSameAs(PerfilVolumenInbound.Contratos);
        for (var centro = 0; centro < PerfilVolumenInbound.Centros; centro++)
            PerfilVolumenInbound.TecsDelCentro(centro).Should().Equal(PerfilVolumenInbound.TecsDelCentro(centro));

        var dnis = (from tec in Enumerable.Range(0, PerfilVolumenInbound.TenantsTec)
                    from trabajador in Enumerable.Range(0, PerfilVolumenInbound.TrabajadoresPorTec)
                    select DatosPruebaSeeder.GenerarDniValido(PerfilVolumenInbound.SemillaDni(tec, trabajador))).ToList();
        dnis.Should().OnlyHaveUniqueItems().And.HaveCount(7 * 40);

        var cifs = Enumerable.Range(0, PerfilVolumenInbound.TenantsTec)
            .Select(t => DatosPruebaSeeder.GenerarCifValido(PerfilVolumenInbound.SemillaCifEmpresa(t)))
            .Append(DatosPruebaSeeder.GenerarCifValido(PerfilVolumenInbound.SemillaCifClienteEmpresarial)).ToList();
        cifs.Should().OnlyHaveUniqueItems();

        var notas = PerfilVolumenInbound.Contratos.Select(c => PerfilVolumenInbound.NotasDelContrato(c.Indice)).ToList();
        notas.Should().OnlyHaveUniqueItems().And.OnlyContain(n => n.StartsWith(PerfilVolumenInbound.PrefijoDeNotas));
        Enumerable.Range(0, PerfilVolumenInbound.Centros).Select(PerfilVolumenInbound.CodigoDelCentro).Should().OnlyHaveUniqueItems();
        Enumerable.Range(0, PerfilVolumenInbound.Centros).Select(PerfilVolumenInbound.NombreDelCentro).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void La_emision_de_todo_documento_es_anterior_a_su_vencimiento()
    {
        foreach (var tipo in PerfilVolumenInbound.TiposDeTrabajador.Concat(PerfilVolumenInbound.TiposDeEmpresa))
            for (var semilla = 0; semilla < 50; semilla++)
                if (PerfilVolumenInbound.DiasDeVencimiento(tipo, semilla) is { } dias)
                    (-dias).Should().BeLessThan(PerfilVolumenInbound.MesesDeEmision(semilla) * 28, $"{tipo}, semilla {semilla}");

        PerfilVolumenInbound.DiasDeVencimiento(PerfilVolumenInbound.TipoEpi, 3).Should().BeNull();
    }

    [Fact]
    public void Los_nombres_de_los_Tenants_son_ocho_distintos_y_no_chocan_con_los_de_la_demo()
    {
        InboundVolumenSeeder.NombresTenants.Should().HaveCount(8).And.OnlyHaveUniqueItems();
        InboundVolumenSeeder.NombresTenants.Should().NotIntersectWith(InboundDemoSeeder.NombresTenants);
        InboundVolumenSeeder.NombresTenants.Should().OnlyContain(n => n.EndsWith("(Inbound volumen)"));
    }
}
