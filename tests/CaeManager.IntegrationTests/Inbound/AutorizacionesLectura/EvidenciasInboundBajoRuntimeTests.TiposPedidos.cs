using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Validar un original del Tenant TEC exige que el contrato de acceso pida su tipo, o uno al que es equivalente; lo ya validado
/// es del Tenant TCE y no depende de lo que se pida después. Un original no pedido no sale por ninguna vía: listado, cola,
/// descarga, vista previa ni copia, tampoco escribiendo la evidencia sin pasar por el Command.
/// </summary>
public partial class EvidenciasInboundBajoRuntimeTests
{
    private async Task DejarDePedirTodoAsync()
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await PedidosDelCentroDePrueba.RetirarAsync(contexto, _contrato.CentroId);
    }

    [Fact]
    public async Task Un_original_de_un_tipo_que_no_se_pide_responde_como_uno_inexistente_y_no_crea_evidencia()
    {
        await DejarDePedirTodoAsync();

        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        async Task<CaeManager.Domain.Common.Error> IntentarAsync(Guid documento) =>
            (await CrearRegistro(contexto, contexto).Handle(
                new(_contrato.Id, documento, _tipoFormacionX, null, Vistas(_formacion)), CancellationToken.None)).Error;

        (await IntentarAsync(_formacion)).Should().Be(EvidenciaInboundErrores.NoEncontrada)
            .And.Be(await IntentarAsync(Guid.NewGuid()));
        (await contexto.EvidenciasInbound.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Un_equivalente_activo_se_valida_y_cubre_el_requisito_en_la_aptitud()
    {
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            await PedidosDelCentroDePrueba.RetirarAsync(contexto, _contrato.CentroId);
            var pedido = new TipoDocumento("Formación de acceso al Centro", null, false, 9, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            contexto.TiposDocumento.Add(pedido);
            var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
            var requisito = plantilla.AnadirRequisito(pedido, requisitoBase: null,
                PedidosDelCentroDePrueba.SinBloquear with { BloqueaAcceso = true });
            contexto.PlantillasRequisitos.Add(plantilla);
            await contexto.SaveChangesAsync();
            contexto.EquivalenciasDocumentales.Add(EquivalenciaDocumental.Crear(
                await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX), requisito));
            await contexto.SaveChangesAsync();
        }

        await using var porteria = Contexto(_lector.Id, _usuarioLector);
        var evaluador = new EvaluadorAptitudInbound(porteria, porteria, porteria, porteria, Alcance());
        async Task<bool> HayUnAptoAsync() => (await evaluador.EvaluarAsync(_contrato.CentroId, null, CancellationToken.None,
            AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria)).Trabajadores.Any(t => t.Dto.Estado == EstadoAptitudInbound.Apto);
        (await HayUnAptoAsync()).Should().BeFalse("control: sin evidencia, el requisito bloquea");

        await RegistrarAsync(_formacion, _tipoFormacionX);

        (await HayUnAptoAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task Las_evidencias_aceptadas_y_sus_copias_siguen_visibles_cuando_el_requisito_se_retira()
    {
        var formacion = await RegistrarAsync(_formacion, _tipoFormacionX);
        var certificado = await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto);
        var antes = await LeerEvidenciaAsync(formacion);

        await DejarDePedirTodoAsync();

        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        (await new LectorDocumentosInboundEnBase(contexto).ArchivoAutorizadoAsync(_contrato.Id, _formacion))
            .Should().BeNull("control: el original ya no se lee");
        (await LeerEvidenciaAsync(formacion)).Should().BeEquivalentTo(antes);
        var delContrato = await new ObtenerEvidenciasInboundQueryHandler(
                contexto, contexto, contexto, Alcance(), Usuario(), new AutorizacionInboundQuePermite())
            .Handle(new(_contrato.Id), CancellationToken.None);
        delContrato!.Select(e => e.Id).Should().BeEquivalentTo([formacion, certificado]);

        var archivoCopiado = (await contexto.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == formacion)).ArchivoUrl;
        await using (var abierta = await Almacen(_lector.Id).AbrirAsync(archivoCopiado!))
        using (var leida = new MemoryStream())
        {
            await abierta.CopyToAsync(leida);
            leida.ToArray().Should().Equal(ContenidoOriginal);
        }

        var copia = await ServirCopiaAsync(_lector.Id, _usuarioLector, certificado);
        copia.Estado.Should().Be(200);
        copia.Cuerpo.Should().Equal(ContenidoAptitud);
    }

    private const string DeTrabajador = "Contrato de trabajo";
    private const string SinTipoPropio = "Nómina";
    private const string DeEmpresa = "Cuentas anuales";

    // Un original más en el Tenant TEC, con su archivo de verdad. Los de Trabajador, de Ana, que está asignada y confirmada.
    private async Task<(Guid Id, byte[] Contenido)> OriginalDeTipoAsync(string nombre)
    {
        var contenido = System.Text.Encoding.UTF8.GetBytes($"%PDF {nombre}");
        var referencia = await Almacen(_contratista.Id).GuardarAsync(new MemoryStream(contenido), "original.pdf");
        await using var tec = Contexto(_contratista.Id);
        var ambito = nombre == DeEmpresa ? AmbitoAplicacion.Empresa : AmbitoAplicacion.Trabajador;
        var tipo = new TipoDocumento(nombre, null, false, 9, ambito, sensibilidad: SensibilidadDocumental.DatosPersonales);
        tec.TiposDocumento.Add(tipo);
        await tec.SaveChangesAsync();
        var original = ambito == AmbitoAplicacion.Empresa
            ? Documento.DeEmpresa((await tec.Empresas.SingleAsync(e => e.EsPropia)).Id, tipo.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, referencia)
            : Documento.DeTrabajador(_ana, tipo.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, referencia);
        tec.Documentos.Add(original);
        await tec.SaveChangesAsync();
        return (original.Id, contenido);
    }

    // El tipo propio con el que el Gestor CAE del Tenant TCE intentaría archivar la copia.
    private async Task<Guid> TipoPropioParaCopiarAsync(string nombre)
    {
        await using var tce = Contexto(_lector.Id);
        var ambito = nombre == DeEmpresa ? AmbitoAplicacion.Empresa : AmbitoAplicacion.Trabajador;
        // «Nómina» no existe en el catálogo del Tenant TCE: se archivaría con otro tipo del mismo ámbito.
        var tipo = new TipoDocumento(nombre == SinTipoPropio ? "Otro documento" : nombre, null, false, 9, ambito,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tce.TiposDocumento.Add(tipo);
        await tce.SaveChangesAsync();
        return tipo.Id;
    }

    private async Task PedirSoloAsync(Guid tipoPropio)
    {
        await using var tce = Contexto(_lector.Id);
        await PedidosDelCentroDePrueba.RetirarAsync(tce, _contrato.CentroId);
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        plantilla.AnadirRequisito(await tce.TiposDocumento.SingleAsync(t => t.Id == tipoPropio), null, PedidosDelCentroDePrueba.SinBloquear);
        tce.PlantillasRequisitos.Add(plantilla);
        await tce.SaveChangesAsync();
    }

    private sealed record Vias(bool Listado, bool Cola, bool Archivo, bool Descarga, bool VistaPrevia);

    private static readonly Vias PorTodas = new(true, true, true, true, true);
    private static readonly Vias PorNinguna = new(false, false, false, false, false);

    private async Task<Vias> ViasAsync(Guid documento, byte[] contenido)
    {
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(tce);
        var listado = (await lector.DocumentosAutorizadosAsync(_contrato.Id)).Any(d => d.DocumentoId == documento);
        var archivo = await lector.ArchivoAutorizadoAsync(_contrato.Id, documento) is not null;
        var cola = (await new ObtenerColaValidacionInboundQueryHandler(tce, Alcance(), Usuario(), lector,
            tce, tce, tce, tce, tce, new AutorizacionInboundQuePermite(), tce).Handle(new(), CancellationToken.None))
            .Any(d => d.DocumentoOrigenId == documento);
        async Task<bool> ServirAsync(Guid? visor)
        {
            var respuesta = await ServirLaRutaAsync(_lector.Id, _usuarioLector, Usuario(), _contrato.Id, visor, documento);
            (respuesta.Estado is 200 or 404).Should().BeTrue($"responde {respuesta.Estado}");
            if (respuesta.Estado == 200) respuesta.Cuerpo.Should().Equal(contenido);
            else respuesta.Cuerpo.Should().BeEmpty();
            return respuesta.Estado == 200;
        }
        return new(listado, cola, archivo, await ServirAsync(null), await ServirAsync(Guid.NewGuid()));
    }

    [Theory]
    [InlineData(DeTrabajador)]
    [InlineData(SinTipoPropio)]
    [InlineData(DeEmpresa)]
    public async Task Un_original_de_un_tipo_que_el_contrato_no_pide_no_sale_por_ninguna_via_ni_se_copia(string nombre)
    {
        var (original, contenido) = await OriginalDeTipoAsync(nombre);
        var tipoPropio = await TipoPropioParaCopiarAsync(nombre);

        (await ViasAsync(_formacion, ContenidoOriginal)).Should().Be(PorTodas, "control: el tipo pedido sale por las cinco");
        (await ViasAsync(original, contenido)).Should().Be(PorNinguna);

        await using (var tce = Contexto(_lector.Id, _usuarioLector))
        {
            (await CrearRegistro(tce, tce).Handle(new(_contrato.Id, original, tipoPropio, null, Vistas(original),
                HuellaVista: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contenido)).ToLowerInvariant()),
                CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        }

        // La misma copia escrita con el runtime sin pasar por el Command: la rechaza la base.
        await using (var tce = Contexto(_lector.Id, _usuarioLector))
        {
            tce.EvidenciasInbound.Add(EvidenciaInbound.Registrar(new(_contrato.Id, _contratista.Id, original, _autorizacion), tipoPropio,
                nombre == DeEmpresa ? new(null, "Empresa contratista", "B10380194") : new(_ana, "Ana Pérez", "12345678Z"),
                _hoy.AddMonths(-1), null, false, null, new($"{_lector.Id:N}/{Guid.NewGuid():N}.pdf", new string('b', 64)),
                _usuarioLector, DateTime.UtcNow, DateTime.UtcNow));
            var error = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => tce.SaveChangesAsync());
            var rechazo = error.InnerException!.InnerException.Should().BeOfType<Npgsql.PostgresException>().Subject;
            (rechazo.SqlState, rechazo.ConstraintName).Should().Be(("42501", "CK_EvidenciasInbound_OrigenNoDisponible"));
        }

        await using (var tce = Contexto(_lector.Id, _usuarioLector))
            (await tce.EvidenciasInbound.CountAsync()).Should().Be(0);
        if (nombre == SinTipoPropio)
            return;

        await PedirSoloAsync(tipoPropio);
        (await ViasAsync(original, contenido)).Should().Be(PorTodas, "control: al pedirlo, el mismo original sale por las cinco");
        (await ViasAsync(_formacion, ContenidoOriginal)).Should().Be(PorNinguna, "y el que ya no se pide deja de salir");
    }

    [Fact]
    public async Task Un_contrato_que_no_pide_nada_no_ensena_ningun_original()
    {
        var (deEmpresa, contenido) = await OriginalDeTipoAsync(DeEmpresa);
        await DejarDePedirTodoAsync();

        foreach (var (original, bytes) in new[] { (_formacion, ContenidoOriginal), (_aptitudMarcada, ContenidoAptitud), (deEmpresa, contenido) })
            (await ViasAsync(original, bytes)).Should().Be(PorNinguna);
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        (await new LectorDocumentosInboundEnBase(tce).DocumentosAutorizadosAsync(_contrato.Id)).Should().BeEmpty();
    }

    /// <summary>
    /// Si el certificado de aptitud se lee sin que el contrato lo pida lo decide solo <c>app_inbound_certificado_aptitud_sin_pedir</c>.
    /// Con <c>true</c> se lee y se valida sin tocar nada más, y ningún otro tipo se cuela, tampoco un informe médico.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_certificado_de_aptitud_no_pedido_se_lee_solo_si_lo_dice_su_unico_punto(bool sinPedir)
    {
        (await ViasAsync(_aptitudMarcada, ContenidoAptitud)).Should().Be(PorTodas, "control: pedido, se lee con cualquiera de las dos");
        await DejarDePedirTodoAsync();
        if (sinPedir)
        {
            await using var propietario = new Npgsql.NpgsqlConnection(_cadena);
            await propietario.OpenAsync();
            await using var orden = new Npgsql.NpgsqlCommand(
                """
                CREATE OR REPLACE FUNCTION public.app_inbound_certificado_aptitud_sin_pedir() RETURNS boolean
                    LANGUAGE sql IMMUTABLE SET search_path TO 'pg_catalog', 'pg_temp' AS $$ SELECT true $$
                """, propietario);
            await orden.ExecuteNonQueryAsync();
        }

        (await ViasAsync(_aptitudMarcada, ContenidoAptitud)).Should().Be(sinPedir ? PorTodas : PorNinguna);
        await using (var tce = Contexto(_lector.Id, _usuarioLector))
        {
            var lector = new LectorDocumentosInboundEnBase(tce);
            (await lector.DocumentosAutorizadosAsync(_contrato.Id)).Select(d => d.DocumentoId)
                .Should().BeEquivalentTo(sinPedir ? new[] { _aptitudMarcada } : []);
            (await lector.ArchivoAutorizadoAsync(_contrato.Id, _informeSinMarca)).Should().BeNull("un informe médico no es el certificado");
        }

        if (sinPedir)
            await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto);
    }
}
