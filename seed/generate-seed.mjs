// Generates the starter catalogue (categories, suppliers, products, discount codes, shipping methods)
// loaded by the .NET API's DatabaseSeeder when Seed:Catalogue is true:
//   - backend/src/Store.Api/Data/Seed/seed.json
// Run (from backend/): node seed/generate-seed.mjs
// These are sample products. Replace them with your own through the admin before launch.
// Photos are Unsplash placeholders (free licence); replace with real photos of the
// exact items you sell - Australian Consumer Law requires product photos to be accurate.

import { writeFileSync, mkdirSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");

// ---------- deterministic random ----------
let s = 20261213;
const rnd = () => ((s = (s * 1664525 + 1013904223) % 4294967296) / 4294967296);
const pick = (a) => a[Math.floor(rnd() * a.length)];
const int = (min, max) => Math.floor(rnd() * (max - min + 1)) + min;

const img = (id) => `https://images.unsplash.com/photo-${id}?auto=format&fit=crop&w=1200&q=80`;
const slugify = (t) => t.toLowerCase().replace(/&/g, "and").replace(/[^a-z0-9]+/g, "-").replace(/(^-|-$)/g, "");

// ---------- reference data ----------
const COLOURS = {
  White: "#F7F7F5", Black: "#1E1E1E", Navy: "#1F2C4C", Maroon: "#7A1F3D", Olive: "#5B6237",
  Sand: "#CDB79E", Charcoal: "#3A3A3C", Sage: "#A7B8A0", Blush: "#E8B4B8", Mustard: "#C9971C",
  Indigo: "#2E3A87", "Stone wash": "#7D95B5", "Dark wash": "#26324F", Khaki: "#A89470",
  Emerald: "#1E6B4F", Ruby: "#9B1B30", Plum: "#5E2A57", Saffron: "#E08A1E", Teal: "#1D6E75",
  Ivory: "#F3EBDD", Gold: "#B7791F", "Sky blue": "#8DB7DC", Mauve: "#B08499", "Grey marle": "#9C9C9C",
  Tortoiseshell: "#6B4226", "Matte black": "#222222", Rose: "#C76E7F", Coral: "#E5735E",
  "Classic red": "#B3202B", Nude: "#C9967A", Berry: "#7D2449", Clear: "#EDEDED",
};

const SIZES = {
  apparel: ["XS", "S", "M", "L", "XL", "XXL"],
  waist: ["28", "30", "32", "34", "36", "38"],
  kids: ["2", "4", "6", "8", "10", "12"],
  cap: ["S", "M", "L"],
  free: ["Free size"],
  one: ["One size"],
  socks: ["3-7", "7-11", "11-14"],
};

const CATEGORIES = [
  { slug: "t-shirts", name: "T-shirts", group: "Clothing", image: img("1562157873-818bc0726f68") },
  { slug: "pants-and-jeans", name: "Pants & jeans", group: "Clothing", image: img("1542272604-787c3835535d") },
  { slug: "activewear", name: "Activewear", group: "Activewear", image: img("1606903037631-f09fd0bd74b4") },
  { slug: "sarees", name: "Sarees", group: "Ethnic wear", image: img("1641699862936-be9f49b1c38d") },
  { slug: "panjabi-and-kurta", name: "Panjabi & kurta", group: "Ethnic wear", image: img("1770359993283-a2c2f386584e") },
  { slug: "tupi", name: "Tupi (prayer caps)", group: "Ethnic wear", image: img("1782237319321-bac65528d4a5") },
  { slug: "underwear-and-socks", name: "Underwear & socks", group: "Clothing", image: img("1585499583264-491df5142e83") },
  { slug: "beauty", name: "Beauty", group: "Beauty", image: img("1512496015851-a90fb38ba796") },
  { slug: "sunglasses", name: "Sunglasses", group: "Accessories", image: img("1511499767150-a48a237f0083") },
  { slug: "kids-clothing", name: "Kids clothing", group: "Kids", image: img("1766918780914-e19d9de76d85") },
];

const SUPPLIERS = [
  { id: 1, name: "Own stock", type: "own", contactEmail: "orders@example.com", connector: "manual", markupPercent: 0, lastSyncAt: null, active: true },
  { id: 2, name: "Melbourne Basics Wholesale", type: "wholesale", contactEmail: "sales@melbasics.example", connector: "csv", markupPercent: 110, lastSyncAt: "2026-12-12T22:10:00Z", active: true },
  { id: 3, name: "Dropshipzone", type: "dropship", contactEmail: "support@dropshipzone.example", connector: "dropshipzone-api", markupPercent: 65, lastSyncAt: "2026-12-13T06:00:00Z", active: true },
];

// ---------- products ----------
// [name, category, department, priceDollars, compareAt|null, colours[], sizeSet, images[], source, extra]
const P = [];
const add = (o) => P.push(o);

const care = "Machine wash cold, gentle cycle. Do not bleach. Line dry in shade. Warm iron. Do not dry clean.";

// T-shirts
add({ name: "Everyday organic cotton tee", cat: "t-shirts", dept: "unisex", price: 29.95, colours: ["White", "Black", "Sage"], sizes: "apparel", images: ["1581655353564-df123a1eb820", "1521572163474-6864f9cf17ab", "1778671394516-8270eac13c42"], source: "own", fabric: "100% organic cotton, 180 gsm", origin: "Made in India", isNew: true, best: true });
add({ name: "Heavyweight boxy tee", cat: "t-shirts", dept: "men", price: 39.95, colours: ["Black", "White", "Charcoal"], sizes: "apparel", images: ["1583743814966-8936f5b7be1a", "1618354691373-d851c5c3a990"], source: "wholesale", fabric: "100% cotton, 240 gsm", origin: "Made in Bangladesh", best: true });
add({ name: "Cotton sprig print tee", cat: "t-shirts", dept: "women", price: 34.95, compare: 44.95, colours: ["Sage", "Black"], sizes: "apparel", images: ["1759572095329-1dcf9522762b", "1759572095384-1a7e646d0d4f"], source: "own", fabric: "100% combed cotton", origin: "Made in India", isNew: true });
add({ name: "Washed pink crew tee", cat: "t-shirts", dept: "men", price: 32.95, colours: ["Blush", "White"], sizes: "apparel", images: ["1622470953794-aa9c70b0fb9d", "1622445275463-afa2ab738c34"], source: "dropship", fabric: "100% cotton", origin: "Made in China" });
add({ name: "Long sleeve rib tee", cat: "t-shirts", dept: "women", price: 42.95, colours: ["White", "Black"], sizes: "apparel", images: ["1620799140408-edc6dcb6d633", "1651761179569-4ba2aa054997"], source: "wholesale", fabric: "95% cotton, 5% elastane", origin: "Made in Vietnam" });
add({ name: "Graphic cat crew tee", cat: "t-shirts", dept: "unisex", price: 36.95, colours: ["White"], sizes: "apparel", images: ["1576566588028-4147f3842f27"], source: "dropship", fabric: "100% cotton", origin: "Made in China" });
add({ name: "Essential tee 3-pack", cat: "t-shirts", dept: "men", price: 69.95, compare: 89.85, colours: ["Black", "White"], sizes: "apparel", images: ["1562157873-818bc0726f68", "1581655353564-df123a1eb820"], source: "own", fabric: "100% cotton, 180 gsm", origin: "Made in Bangladesh", best: true });

// Pants & jeans
add({ name: "Tapered stretch chino", cat: "pants-and-jeans", dept: "men", price: 69.95, colours: ["Sand", "Black", "Olive"], sizes: "waist", images: ["1788380944948-f5fe4a3b3a13", "1788380945240-6a630ade7d2e", "1791573391881-98b6b072e7ff"], source: "wholesale", fabric: "98% cotton, 2% elastane", origin: "Made in Bangladesh", best: true });
add({ name: "Relaxed linen-blend trouser", cat: "pants-and-jeans", dept: "women", price: 79.95, colours: ["Sand", "Ivory"], sizes: "apparel", images: ["1789238052416-d6c439162025"], source: "own", fabric: "55% linen, 45% cotton", origin: "Made in India", isNew: true });
add({ name: "Slim tailored black pant", cat: "pants-and-jeans", dept: "men", price: 74.95, colours: ["Black", "Charcoal"], sizes: "waist", images: ["1584865288642-42078afe6942", "1584864783592-f1d6d4fcd1d0"], source: "wholesale", fabric: "65% polyester, 35% viscose", origin: "Made in China" });
add({ name: "Straight leg denim jean", cat: "pants-and-jeans", dept: "men", price: 89.95, compare: 109.95, colours: ["Stone wash", "Dark wash"], sizes: "waist", images: ["1714143136372-ddaf8b606da7", "1602293589930-45aad59ba3ab", "1637069585336-827b298fe84a"], source: "dropship", fabric: "99% cotton, 1% elastane, 12 oz denim", origin: "Made in Pakistan", best: true });
add({ name: "High rise mom jean", cat: "pants-and-jeans", dept: "women", price: 84.95, colours: ["Stone wash", "Indigo"], sizes: "apparel", images: ["1598554747436-c9293d6a588f", "1542272604-787c3835535d"], source: "dropship", fabric: "100% cotton denim", origin: "Made in Pakistan" });
add({ name: "Wide leg rigid denim", cat: "pants-and-jeans", dept: "women", price: 94.95, colours: ["Dark wash"], sizes: "apparel", images: ["1604176354204-9268737828e4", "1631112230741-446762ee05ac"], source: "own", fabric: "100% cotton, 13 oz rigid denim", origin: "Made in Bangladesh", isNew: true });

// Activewear
add({ name: "Sculpt high-waist legging", cat: "activewear", dept: "women", price: 59.95, colours: ["Blush", "Black", "Mauve"], sizes: "apparel", images: ["1606902965551-dce093cda6e7", "1606903037631-f09fd0bd74b4"], source: "own", fabric: "78% nylon, 22% elastane, squat-proof", origin: "Made in Sri Lanka", best: true, isNew: true });
add({ name: "Studio longline sports bra", cat: "activewear", dept: "women", price: 44.95, colours: ["Black", "Mauve"], sizes: "apparel", images: ["1584863495140-a320b13a11a8", "1641808895522-d36eff88fee8"], source: "own", fabric: "78% nylon, 22% elastane, medium support", origin: "Made in Sri Lanka" });
add({ name: "Ribbed seamless set top", cat: "activewear", dept: "women", price: 49.95, compare: 64.95, colours: ["Sand", "Black"], sizes: "apparel", images: ["1641808895522-d36eff88fee8"], source: "dropship", fabric: "90% nylon, 10% elastane", origin: "Made in China" });
add({ name: "Training muscle tank", cat: "activewear", dept: "men", price: 34.95, colours: ["Navy", "Grey marle", "White"], sizes: "apparel", images: ["1591027480007-a42f6ef886c3", "1574680376345-b2995af0324f", "1549476464-37392f717541"], source: "wholesale", fabric: "60% cotton, 40% polyester", origin: "Made in Bangladesh", best: true });
add({ name: "Lightweight 7-inch run short", cat: "activewear", dept: "men", price: 44.95, colours: ["Black", "Navy"], sizes: "apparel", images: ["1595078475328-1ab05d0a6a0e", "1579758682665-53a1a614eea6"], source: "dropship", fabric: "100% recycled polyester, inner brief", origin: "Made in Vietnam" });
add({ name: "Court tracksuit set", cat: "activewear", dept: "women", price: 119.95, colours: ["Mustard"], sizes: "apparel", images: ["1515886657613-9f3515b0c78f"], source: "dropship", fabric: "100% polyester tricot", origin: "Made in China", isNew: true });

// Sarees
const sareeAttr = (fabric, work) => ({ fabric, sareeLength: "5.5 m", blousePiece: "0.8 m unstitched", work, occasion: "Festive, wedding" });
add({ name: "Royal purple Banarasi silk saree", cat: "sarees", dept: "women", price: 249.0, colours: ["Plum"], sizes: "free", images: ["1641699862936-be9f49b1c38d", "1787554497632-1727c23e58cb"], source: "own", fabric: "Banarasi art silk with zari", origin: "Made in India", isNew: true, festive: true, attrs: sareeAttr("Banarasi art silk", "Gold zari weave") });
add({ name: "Emerald Kanjivaram-style saree", cat: "sarees", dept: "women", price: 289.0, compare: 329.0, colours: ["Emerald"], sizes: "free", images: ["1679006831648-7c9ea12e5807"], source: "own", fabric: "Soft silk blend", origin: "Made in India", festive: true, best: true, attrs: sareeAttr("Soft silk blend", "Contrast zari border") });
add({ name: "Sunset georgette party saree", cat: "sarees", dept: "women", price: 159.0, colours: ["Coral", "Saffron"], sizes: "free", images: ["1617627143750-d86bc21e42bb"], source: "wholesale", fabric: "Georgette", origin: "Made in India", festive: true, attrs: sareeAttr("Georgette", "Sequin and embroidery") });
add({ name: "Ruby Jamdani-style cotton saree", cat: "sarees", dept: "women", price: 189.0, colours: ["Ruby"], sizes: "free", images: ["1610030469983-98e550d6193c", "1781194519715-a1d72e169b35"], source: "own", fabric: "Handloom cotton", origin: "Made in Bangladesh", best: true, festive: true, attrs: sareeAttr("Handloom cotton", "Woven motifs") });
add({ name: "Printed everyday chiffon saree", cat: "sarees", dept: "women", price: 99.0, colours: ["Teal", "Mustard"], sizes: "free", images: ["1769275061721-bb6439d24ebc", "1769275061202-cf3ef67d7279"], source: "wholesale", fabric: "Chiffon", origin: "Made in India", attrs: sareeAttr("Chiffon", "Digital print") });
add({ name: "Classic red bridal saree", cat: "sarees", dept: "women", price: 399.0, colours: ["Classic red"], sizes: "free", images: ["1618901185975-d59f7091bcfe", "1727430228383-aa1fb59db8bf"], source: "own", fabric: "Silk blend", origin: "Made in India", festive: true, attrs: sareeAttr("Pure silk blend", "Heavy zari and stonework") });
add({ name: "Charcoal satin evening saree", cat: "sarees", dept: "women", price: 169.0, colours: ["Charcoal"], sizes: "free", images: ["1610030469668-8e9f641aaf27"], source: "dropship", fabric: "Satin", origin: "Made in India", attrs: sareeAttr("Satin", "Plain with lace border") });

// Panjabi & kurta
const panjabiAttr = (fabric) => ({ fabric, fit: "Regular fit, knee length", occasion: "Eid, weddings, everyday" });
add({ name: "Blue cotton panjabi", cat: "panjabi-and-kurta", dept: "men", price: 79.95, colours: ["Navy", "Sky blue", "White"], sizes: "apparel", images: ["1770359993283-a2c2f386584e", "1774437563122-d31cda575cfe"], source: "own", fabric: "100% cotton", origin: "Made in Bangladesh", best: true, festive: true, attrs: panjabiAttr("100% cotton") });
add({ name: "Olive slub linen kurta", cat: "panjabi-and-kurta", dept: "men", price: 89.95, colours: ["Olive", "Ivory"], sizes: "apparel", images: ["1727835523545-70ee992b5763", "1727835523550-18478cacefa2"], source: "own", fabric: "Linen-cotton slub", origin: "Made in India", isNew: true, festive: true, attrs: panjabiAttr("Linen-cotton slub") });
add({ name: "Mustard festive panjabi", cat: "panjabi-and-kurta", dept: "men", price: 99.95, compare: 129.95, colours: ["Mustard"], sizes: "apparel", images: ["1701365676249-9d7ab5022dec"], source: "wholesale", fabric: "Cotton silk with embroidered placket", origin: "Made in Bangladesh", festive: true, attrs: panjabiAttr("Cotton silk") });
add({ name: "Black embroidered panjabi", cat: "panjabi-and-kurta", dept: "men", price: 109.95, colours: ["Black"], sizes: "apparel", images: ["1711044871601-301f9b0ecf91"], source: "wholesale", fabric: "Viscose blend with thread embroidery", origin: "Made in India", festive: true, attrs: panjabiAttr("Viscose blend") });
add({ name: "White Eid panjabi with cap", cat: "panjabi-and-kurta", dept: "men", price: 119.95, colours: ["White"], sizes: "apparel", images: ["1765776748692-ce409b809816"], source: "own", fabric: "100% cotton", origin: "Made in Bangladesh", festive: true, best: true, attrs: panjabiAttr("100% cotton") });

// Tupi
const tupiAttr = (m) => ({ material: m, sizing: "S 54-55 cm, M 56-57 cm, L 58-59 cm head circumference" });
add({ name: "White knitted tupi", cat: "tupi", dept: "men", price: 14.95, colours: ["White"], sizes: "cap", images: ["1765039425131-898be9e42b16"], source: "own", fabric: "100% cotton knit", origin: "Made in Bangladesh", best: true, attrs: tupiAttr("100% cotton knit") });
add({ name: "Embroidered velvet tupi", cat: "tupi", dept: "men", price: 24.95, colours: ["Black", "Maroon"], sizes: "cap", images: ["1782237319321-bac65528d4a5"], source: "wholesale", fabric: "Velvet with thread embroidery", origin: "Made in Pakistan", festive: true, attrs: tupiAttr("Velvet") });
add({ name: "Crochet colour tupi", cat: "tupi", dept: "men", price: 19.95, colours: ["Teal", "Saffron"], sizes: "cap", images: ["1680339420556-9158ce540998"], source: "dropship", fabric: "Cotton crochet", origin: "Made in India", attrs: tupiAttr("Cotton crochet") });

// Underwear & socks (hygiene final sale)
add({ name: "Bamboo crew socks 3-pack", cat: "underwear-and-socks", dept: "unisex", price: 24.95, colours: ["Sky blue", "Sage"], sizes: "socks", images: ["1585499583264-491df5142e83", "1640026199235-c24aa417b552"], source: "own", fabric: "80% bamboo viscose, 17% nylon, 3% elastane", origin: "Made in China", hygiene: true, best: true });
add({ name: "Everyday ankle socks 5-pack", cat: "underwear-and-socks", dept: "unisex", price: 19.95, colours: ["Grey marle", "White"], sizes: "socks", images: ["1613151848917-80e67f421fff"], source: "wholesale", fabric: "Cotton blend", origin: "Made in China", hygiene: true });
add({ name: "Colour block socks 2-pack", cat: "underwear-and-socks", dept: "women", price: 16.95, colours: ["Blush", "Mustard"], sizes: "socks", images: ["1564379976409-79bd0786fff1", "1640025867572-f6b3a8410c81"], source: "dropship", fabric: "Cotton blend", origin: "Made in China", hygiene: true, isNew: true });
add({ name: "Cotton singlet 2-pack", cat: "underwear-and-socks", dept: "men", price: 29.95, colours: ["White", "Black"], sizes: "apparel", images: ["1549476464-37392f717541"], source: "own", fabric: "100% combed cotton", origin: "Made in Bangladesh", hygiene: true });
add({ name: "Navy business socks 3-pack", cat: "underwear-and-socks", dept: "men", price: 22.95, colours: ["Navy"], sizes: "socks", images: ["1615486364462-ef6363adbc18"], source: "wholesale", fabric: "Mercerised cotton", origin: "Made in Turkey", hygiene: true });

// Beauty (ingredients required: Cosmetics Information Standard 2020). Sample lists: replace with the real label.
const lipIng = "Ricinus Communis (Castor) Seed Oil, Octyldodecanol, Candelilla Cera, Copernicia Cerifera (Carnauba) Wax, Tocopherol, Parfum. May contain: CI 77491, CI 15850, CI 77891, CI 45410.";
add({ name: "Velvet matte lipstick", cat: "beauty", dept: "women", price: 24.95, colours: ["Classic red", "Nude", "Berry", "Rose"], sizes: "one", images: ["1631214499500-2e34edcaccfe", "1773372238338-f26460145162", "1626895872564-b691b6877b83"], source: "wholesale", origin: "Made in Korea", hygiene: true, best: true, isNew: true, attrs: { netContent: "3.5 g", ingredients: lipIng, dangerousGoods: false } });
add({ name: "Liquid lip stain", cat: "beauty", dept: "women", price: 22.95, colours: ["Classic red", "Coral"], sizes: "one", images: ["1760860992755-c432351d47e9", "1773372238316-5f080152bcf1"], source: "dropship", origin: "Made in Korea", hygiene: true, attrs: { netContent: "6 ml", ingredients: "Isododecane, Dimethicone, Trimethylsiloxysilicate, Silica, Phenoxyethanol. May contain: CI 15850, CI 77491.", dangerousGoods: false } });
add({ name: "Soft focus brush set (8 pc)", cat: "beauty", dept: "women", price: 39.95, compare: 54.95, colours: ["Blush"], sizes: "one", images: ["1596462502278-27bfdc403348"], source: "wholesale", origin: "Made in China", attrs: { netContent: "8 brushes", ingredients: "Not applicable - synthetic fibre brushes", dangerousGoods: false } });
add({ name: "Niacinamide 10% serum", cat: "beauty", dept: "unisex", price: 29.95, colours: ["Clear"], sizes: "one", images: ["1608571423902-eed4a5ad8108", "1573461160327-b450ce3d8e7f"], source: "own", origin: "Made in Australia", hygiene: true, best: true, attrs: { netContent: "30 ml", ingredients: "Aqua, Niacinamide, Pentylene Glycol, Zinc PCA, Tamarindus Indica Seed Gum, Xanthan Gum, Carrageenan, Phenoxyethanol, Ethylhexylglycerin.", dangerousGoods: false } });
add({ name: "Barrier repair day cream", cat: "beauty", dept: "unisex", price: 34.95, colours: ["Clear"], sizes: "one", images: ["1585945037805-5fd82c2e60b1", "1552046122-03184de85e08"], source: "own", origin: "Made in Australia", hygiene: true, isNew: true, attrs: { netContent: "50 ml", ingredients: "Aqua, Glycerin, Caprylic/Capric Triglyceride, Cetearyl Alcohol, Ceramide NP, Squalane, Panthenol, Allantoin, Phenoxyethanol.", dangerousGoods: false } });
add({ name: "Hydrating body lotion", cat: "beauty", dept: "unisex", price: 19.95, colours: ["Clear"], sizes: "one", images: ["1619451427882-6aaaded0cc61"], source: "dropship", origin: "Made in Australia", hygiene: true, attrs: { netContent: "400 ml", ingredients: "Aqua, Glycerin, Butyrospermum Parkii (Shea) Butter, Cetyl Alcohol, Dimethicone, Parfum, Phenoxyethanol.", dangerousGoods: false } });
add({ name: "Charcoal clarifying cleanser", cat: "beauty", dept: "men", price: 21.95, colours: ["Clear"], sizes: "one", images: ["1620916297397-a4a5402a3c6c"], source: "wholesale", origin: "Made in Korea", hygiene: true, attrs: { netContent: "150 ml", ingredients: "Aqua, Sodium Cocoyl Glycinate, Glycerin, Charcoal Powder, Salicylic Acid, Citric Acid, Phenoxyethanol.", dangerousGoods: false } });

// Sunglasses (AS/NZS 1067.1 lens category required)
const sg = (cat, uv = "UV400, 100% UVA/UVB") => ({ lensCategory: cat, standard: "AS/NZS 1067.1:2016", uvProtection: uv, frame: "Acetate", drivingSuitable: cat < 4 });
add({ name: "Round gold wire sunglasses", cat: "sunglasses", dept: "unisex", price: 49.95, colours: ["Gold"], sizes: "one", images: ["1511499767150-a48a237f0083"], source: "own", origin: "Made in China", best: true, attrs: { ...sg(2), frame: "Metal" } });
add({ name: "Square acetate sunglasses", cat: "sunglasses", dept: "unisex", price: 59.95, colours: ["Matte black", "Tortoiseshell"], sizes: "one", images: ["1584036553516-bf83210aa16c", "1610136649349-0f646f318053"], source: "wholesale", origin: "Made in China", best: true, attrs: sg(3) });
add({ name: "Tinted orange festival shades", cat: "sunglasses", dept: "unisex", price: 39.95, colours: ["Coral"], sizes: "one", images: ["1764783103855-2b747b9c8417", "1785672021160-29cccd65500d"], source: "dropship", origin: "Made in China", isNew: true, attrs: sg(1) });
add({ name: "Ivory cat-eye sunglasses", cat: "sunglasses", dept: "women", price: 54.95, colours: ["Ivory"], sizes: "one", images: ["1577803645773-f96470509666", "1508296695146-257a814070b4"], source: "wholesale", origin: "Made in China", attrs: sg(3) });
add({ name: "Polarised everyday aviator", cat: "sunglasses", dept: "men", price: 69.95, compare: 89.95, colours: ["Matte black"], sizes: "one", images: ["1608539733292-190446b22b83", "1611222777277-61319d63ca94"], source: "own", origin: "Made in China", attrs: { ...sg(3, "UV400, polarised"), frame: "Metal" } });
add({ name: "Mountain glacier lens shades", cat: "sunglasses", dept: "unisex", price: 79.95, colours: ["Matte black"], sizes: "one", images: ["1653038282189-803202722a05"], source: "dropship", origin: "Made in China", attrs: sg(4) });

// Kids
add({ name: "Kids essential white tee", cat: "kids-clothing", dept: "kids", price: 16.95, colours: ["White"], sizes: "kids", images: ["1622290291468-a28f7a7dc6a8"], source: "own", fabric: "100% cotton", origin: "Made in Bangladesh", best: true });
add({ name: "Kids fleece zip jacket", cat: "kids-clothing", dept: "kids", price: 44.95, colours: ["Navy", "Mustard"], sizes: "kids", images: ["1768383235583-99e9d8c836b0"], source: "dropship", fabric: "100% polyester polar fleece", origin: "Made in China", isNew: true });
add({ name: "Toddler cotton romper set", cat: "kids-clothing", dept: "kids", price: 34.95, colours: ["Sand", "Sage"], sizes: "kids", images: ["1766918780914-e19d9de76d85", "1766918780914-5df4a5a98c44"], source: "wholesale", fabric: "100% organic cotton", origin: "Made in India" });
add({ name: "Girls long sleeve play dress", cat: "kids-clothing", dept: "kids", price: 39.95, compare: 49.95, colours: ["Blush", "Mustard"], sizes: "kids", images: ["1560506840-ec148e82a604"], source: "wholesale", fabric: "95% cotton, 5% elastane", origin: "Made in China" });
add({ name: "Kids white party dress", cat: "kids-clothing", dept: "kids", price: 54.95, colours: ["White"], sizes: "kids", images: ["1684244160171-97f5dac39204"], source: "own", fabric: "Cotton voile with lining", origin: "Made in India", festive: true });
add({ name: "Kids grey basic shirt", cat: "kids-clothing", dept: "kids", price: 24.95, colours: ["Grey marle"], sizes: "kids", images: ["1564584217132-2271feaeb3c5"], source: "own", fabric: "100% cotton", origin: "Made in Bangladesh" });

// ---------- build ----------
const catBySlug = Object.fromEntries(CATEGORIES.map((c, i) => [c.slug, { ...c, id: i + 1 }]));
const supplierFor = { own: 1, wholesale: 2, dropship: 3 };
const now = new Date("2026-12-13T00:00:00Z");

let variantId = 1;
const products = P.map((p, i) => {
  const id = i + 1;
  const slug = slugify(p.name);
  const priceCents = Math.round(p.price * 100);
  const compareCents = p.compare ? Math.round(p.compare * 100) : null;
  const sizes = SIZES[p.sizes];
  const variants = [];
  for (const colour of p.colours) {
    for (const size of sizes) {
      // some sold out, some low stock - shows the variant model in the UI
      const r = rnd();
      const stock = r < 0.12 ? 0 : r < 0.25 ? int(1, 4) : int(6, 60);
      const sizeStep = sizes.indexOf(size);
      const surcharge = p.sizes === "apparel" && size === "XXL" ? 300 : 0; // shows price-per-variant
      variants.push({
        id: variantId++,
        sku: `${slug.slice(0, 10).toUpperCase().replace(/-/g, "")}-${colour.slice(0, 3).toUpperCase()}-${size.replace(/\s/g, "").toUpperCase()}`,
        size,
        colour,
        colourHex: COLOURS[colour] ?? "#999999",
        priceCents: priceCents + surcharge,
        compareAtCents: compareCents ? compareCents + surcharge : null,
        stock,
        weightGrams: p.cat === "sarees" ? 650 : p.cat === "pants-and-jeans" ? 550 : p.cat === "beauty" ? 120 : 250 + sizeStep * 10,
        active: true,
      });
    }
  }
  const attributes = { ...(p.attrs ?? {}) };
  if (p.fabric && !attributes.fabric) attributes.fabric = p.fabric;
  if (!["beauty", "sunglasses"].includes(p.cat)) attributes.care = care;
  const created = new Date(now.getTime() - (p.isNew ? int(1, 20) : int(30, 300)) * 86400000);
  return {
    id,
    slug,
    name: p.name,
    brand: p.source === "own" ? "Emberly" : p.source === "wholesale" ? "Studio Basics" : "Partner label",
    categoryId: catBySlug[p.cat].id,
    categorySlug: p.cat,
    department: p.dept,
    description: describe(p),
    images: p.images.map(img),
    attributes,
    countryOfOrigin: p.origin,
    isNew: !!p.isNew,
    isBestSeller: !!p.best,
    isFestive: !!p.festive,
    hygieneFinalSale: !!p.hygiene,
    source: p.source,
    supplierId: supplierFor[p.source],
    status: "Published",
    rating: Math.round((3.9 + rnd() * 1.1) * 10) / 10,
    reviewCount: int(3, 420),
    createdAt: created.toISOString(),
    variants,
  };
});

function describe(p) {
  const c = p.cat;
  if (c === "sarees") return `A ${p.name.toLowerCase()} made for celebrations. Drapes softly, holds pleats well and comes with an unstitched blouse piece so you can have it tailored to fit.`;
  if (c === "panjabi-and-kurta") return `Our ${p.name.toLowerCase()} is cut in a comfortable regular fit with side pockets. Easy to dress up for Eid and weddings or wear on a warm Adelaide evening.`;
  if (c === "tupi") return `A lightweight ${p.name.toLowerCase()} that keeps its shape and sits comfortably through prayers. Hand finished.`;
  if (c === "beauty") return `${p.name} - a long-wearing everyday staple. Dermatologically tested, cruelty free and free from parabens. Full ingredient list below.`;
  if (c === "sunglasses") return `${p.name} with lenses tested to the Australian sunglasses standard. Comes with a soft pouch and cleaning cloth.`;
  if (c === "underwear-and-socks") return `${p.name}. Soft, breathable and built to last wash after wash. For hygiene reasons this item can't be returned for change of mind.`;
  if (c === "kids-clothing") return `${p.name}, made to be played in. Soft against skin, tough at the seams and easy to wash.`;
  if (c === "activewear") return `${p.name} with four-way stretch, sweat-wicking fabric and flat seams that won't rub. Made for the gym, the studio and everything after.`;
  return `${p.name} in a fabric that softens with every wash. A wardrobe basic designed to be worn on repeat.`;
}

// ---------- checkout settings ----------
const shippingMethods = [
  { code: "AUS_PARCEL_REGULAR", name: "Parcel Post", cents: 995 },
  { code: "AUS_PARCEL_EXPRESS", name: "Express Post", cents: 1495 },
  { code: "AUS_PARCEL_LOCKER", name: "Parcel Locker", cents: 895 },
];

const discounts = [
  { id: 1, code: "WELCOME10", type: "percent", value: 10, minSubtotalCents: 0, active: true, expiresAt: "2027-06-30T23:59:59Z", usageCount: 0 },
  { id: 2, code: "EID15", type: "percent", value: 15, minSubtotalCents: 10000, active: true, expiresAt: "2027-04-30T23:59:59Z", usageCount: 0 },
  { id: 3, code: "FREESHIP", type: "free_shipping", value: 0, minSubtotalCents: 5000, active: false, expiresAt: null, usageCount: 0 },
];

const seed = {
  generatedAt: now.toISOString(),
  notice: "Sample catalogue - replace with your own products before launch",
  categories: Object.values(catBySlug),
  suppliers: SUPPLIERS,
  products,
  discounts,
  shippingMethods,
};

for (const out of ["src/Store.Api/Data/Seed/seed.json"]) {
  const file = resolve(root, out);
  mkdirSync(dirname(file), { recursive: true });
  writeFileSync(file, JSON.stringify(seed, null, 2));
}
console.log(`products=${products.length} variants=${variantId - 1}`);
