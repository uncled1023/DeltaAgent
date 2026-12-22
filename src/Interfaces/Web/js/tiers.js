// How far Delta may go by itself with something it could do, in the words every page uses (AutonomyTier).
export const TIERS = {
  inform: ['Only tell me', 'You hear about it. Nothing is prepared.'],
  stage: ['Ask first', "It's ready, and waits for your tap."],
  actAndNotify: ['Do it, then tell me', "It's done, and you get a notification."],
  autonomous: ['Just do it', "It's done quietly. You can see it here."],
};
export const TIER_NAMES = Object.fromEntries(Object.entries(TIERS).map(([k, [name]]) => [k, name]));
