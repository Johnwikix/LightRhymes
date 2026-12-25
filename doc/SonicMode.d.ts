/** 音域回响 v1。仅供编辑器使用，在脚本中用 JSDoc 标注 onFrame 的两个参数。 */
interface SonicFrame {
    /** 渲染累计秒数，与歌曲播放位置无关。 */
    readonly time: number;
    /** 秒，0 到 0.1。 */
    readonly delta: number;
    /** 本帧触发强度，无触发或重置时为零。 */
    readonly pulse: number;
    readonly meteor: number;
    /** 本帧丢弃上一帧模拟历史。 */
    readonly layoutReset: boolean;
    /** 场景输入纹理的物理像素尺寸。 */
    readonly renderWidth: number;
    readonly renderHeight: number;

    /** 512 个线性频段，索引 0 到 511。 */
    band(index: number): number;
    /** 通用特征 0 到 17，分组频谱 18 到 36。 */
    feature(index: number): number;
    /** 按 parameters 声明顺序从 0 开始。 */
    param(index: number): number;
}

interface SonicOutput {
    /** 写入本帧 uniforms[index]。索引 0 到 15，分量为 ±1000000 以内的有限数。 */
    uniform(index: number, x: number, y: number, z: number, w: number): void;
}

type SonicOnFrame = (frame: SonicFrame, output: SonicOutput) => void;
