"""Fine-tune a local YOLO26 detector and write a self-contained ONNX file."""

import json
from pathlib import Path
import sys


def main():
    import onnx
    import torch
    from ultralytics import YOLO

    dataset, output, checkpoint, epochs, image_size, device = sys.argv[1:]
    torch.set_num_threads(2)
    model = YOLO(checkpoint, task="detect")
    model.train(
        data=dataset, epochs=int(epochs), imgsz=int(image_size), device=device,
        batch=2, workers=0, cache=False, plots=False,
        project=str(Path(dataset).parent / "runs"), name="detector",
    )
    best = YOLO(str(model.trainer.best), task="detect")
    exported = best.export(format="onnx", imgsz=int(image_size), batch=1,
                           dynamic=False, nms=False, simplify=False, opset=17,
                           end2end=True, max_det=300, device="cpu")
    graph = onnx.load(exported)
    labels = [str(best.names[index]).lower() for index in range(len(best.names))]
    prop = graph.metadata_props.add()
    prop.key = "keq_classes"
    prop.value = json.dumps(labels, ensure_ascii=False)
    onnx.save(graph, output)


if __name__ == "__main__":
    main()
