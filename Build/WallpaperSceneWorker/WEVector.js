import { deg2rad, rad2deg } from 'WEMath';
export function angleVector2(angle) {
    return new Vec2(Math.cos(angle * deg2rad), Math.sin(angle * deg2rad));
}
export function vectorAngle2(direction) {
    return Math.atan2(direction.y, direction.x) * rad2deg;
}
