using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Data.Seed;

/// <summary>Seed estático das 10 categorias (5 do Grupo 1, 5 do Grupo 2) com keywords de busca.</summary>
public static class CategorySeed
{
    public static readonly Category[] Data =
    [
        new() { Id = 1, Name = "Capinhas e películas",     Group = CategoryGroup.MobileAcc,      Keywords = ["capinha", "capa celular", "película", "screen protector", "phone case", "手机壳"] },
        new() { Id = 2, Name = "Carregadores e cabos",     Group = CategoryGroup.MobileAcc,      Keywords = ["carregador turbo", "cabo usb-c", "cabo lightning", "fast charger", "type-c cable"] },
        new() { Id = 3, Name = "Fones TWS",                Group = CategoryGroup.MobileAcc,      Keywords = ["fone bluetooth", "fone tws", "earbuds", "wireless earphone", "蓝牙耳机"] },
        new() { Id = 4, Name = "Power banks",              Group = CategoryGroup.MobileAcc,      Keywords = ["power bank", "bateria portátil", "carregador portátil", "10000mah", "20000mah"] },
        new() { Id = 5, Name = "Suportes e acessórios",    Group = CategoryGroup.MobileAcc,      Keywords = ["suporte celular", "anel magnético", "magsafe", "phone holder", "ring holder"] },
        new() { Id = 6, Name = "Smartwatches",             Group = CategoryGroup.HotElectronics, Keywords = ["smartwatch", "relógio inteligente", "smart watch", "智能手表"] },
        new() { Id = 7, Name = "Drones",                   Group = CategoryGroup.HotElectronics, Keywords = ["drone", "drone câmera", "e88 pro", "quadcopter", "无人机"] },
        new() { Id = 8, Name = "Caixas de som Bluetooth",  Group = CategoryGroup.HotElectronics, Keywords = ["caixa de som bluetooth", "bluetooth speaker", "mini speaker"] },
        new() { Id = 9, Name = "Mini projetores",          Group = CategoryGroup.HotElectronics, Keywords = ["mini projetor", "projetor portátil", "mini projector", "投影仪"] },
        new() { Id = 10, Name = "Gadgets automotivos",     Group = CategoryGroup.HotElectronics, Keywords = ["suporte veicular", "carregador veicular", "transmissor fm", "car charger"] },
    ];
}
