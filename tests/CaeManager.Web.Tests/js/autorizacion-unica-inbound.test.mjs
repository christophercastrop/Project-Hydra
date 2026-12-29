import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const leer = ruta => readFileSync(new URL('../../../src/CaeManager.Web/Features/Inbound/' + ruta, import.meta.url), 'utf8');

test('El aviso se aloja en la banda fija y enlaza con la pantalla que permite decidir', () => {
    const marco = leer('../../Components/Layout/MainLayout.razor');
    const bandas = marco.slice(marco.indexOf('data-bandas-sistema'), marco.indexOf('<BarraSeccion'));
    assert.ok(bandas.includes('<BandaDeEntrada '));
    const banda = leer('../../Components/Layout/BandaDeEntrada.razor');
    const entrada = leer('TenantTec/Components/PrimerAccesoTecGate.razor');
    assert.ok(banda.includes('<SectionOutlet SectionName="aviso-entrada"'));
    assert.match(entrada, /<SectionContent SectionName="aviso-entrada">[^]*?href="\/inbound\/quien-lee"/);
});

test('La confirmación conjunta tiene textos propios en ambos idiomas y nombra al Cliente empresarial', () => {
    const pagina = leer('TenantTec/Pages/MisContratosAcceso.razor');
    assert.ok(pagina.includes('Textos["McConfirmarTitulo", elegido.Cliente]'));
    assert.ok(pagina.includes('Mensaje="@Textos["McConfirmarLectura"]"'));
    for (const idioma of ['', '.ca-ES']) {
        const recursos = leer('TenantTec/Recursos/TextosInboundTenantTec' + idioma + '.resx');
        assert.match(recursos, /name="McConfirmarTitulo"[^>]*>\s*<value>[^<]*\{0\}/);
        assert.match(recursos, /name="McConfirmarLectura"[^>]*>\s*<value>[^<]*(?:Trabajadores|Treballadors)/);
    }
});

test('Inicio explica la misma lectura condicional que Mis contratos antes de confirmar, sin mencionar filtros', () => {
    const aviso = leer('TenantTec/Components/AvisoContratoNuevo.razor');
    const nota = aviso.slice(aviso.indexOf('role="note"'), aviso.indexOf('<Pie>'));
    assert.ok(nota.includes('Textos["AvNotaC"]'));
    assert.ok(nota.includes('Textos["McConfirmarLectura"]'));
    assert.ok(leer('TenantTec/Pages/MisContratosAcceso.razor').includes('Textos["McConfirmarContratos"]'));
    for (const idioma of ['', '.ca-ES']) {
        const recursos = leer('TenantTec/Recursos/TextosInboundTenantTec' + idioma + '.resx');
        const valor = clave => recursos.match(new RegExp(`name="${clave}"[^>]*>\\s*<value>([^<]+)`))[1];
        assert.match(valor('McConfirmarLectura'), /^Si .*vigent.*(?:generales|generals).*(?:Trabajadores|Treballadors).*(?:Centros|Centres).*(?:solo|només).*(?:requisitos|requisits)/);
        assert.doesNotMatch(valor('McConfirmarLectura'), /filtros|filtres/);
        assert.match(valor('McConfirmarLectura'), /(?:asignación|assignació) confirmada.*(?:no concede la autorización|no atorga l’autorització)/);
        assert.match(valor('AvNotaC'), /(?:vencidos o cerrados|vençuts o tancats)/);
        assert.match(valor('AvNotaC'), /(?:todos|tots).*(?:pendientes|pendents).*(?:automáticamente|automàticament)/);
        assert.match(valor('McConfirmarContratos'), /(?:todos|tots).*(?:pendientes|pendents).*(?:filtros|filtres)/);
    }
});
