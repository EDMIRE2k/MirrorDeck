namespace MirrorDeck.Core.Models;

public sealed record AudioSessionStatus(bool Running, bool Receiving, double Peak, string Detail);
